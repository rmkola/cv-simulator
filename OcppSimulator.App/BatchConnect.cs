using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Ocpp.Core.Domain;
using Ocpp.Core.Messages;
using Ocpp.Core.Protocol;

namespace OcppSimulator.App;

public static class BatchConnect
{
    private static readonly ConcurrentDictionary<string, ChargePoint> _stations = new();
    private static readonly ConcurrentDictionary<string, StreamWriter> _logWriters = new();
    private static readonly ConcurrentDictionary<string, SessionState> _states = new();
    private static readonly string PipePrefix = "cv_sim_";

    public static async Task Run(string filePath)
    {
        if (!File.Exists(filePath))
        {
            Console.WriteLine($"Dosya bulunamadı: {filePath}");
            return;
        }

        var codes = File.ReadAllLines(filePath)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l.Trim())
            .Distinct()
            .ToList();

        Console.WriteLine($"Toplam {codes.Count} istasyon bağlanacak...");
        Console.WriteLine("Durdurmak için Ctrl+C\n");

        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "OcppSimulator", "logs");
        Directory.CreateDirectory(logDir);

        int connected = 0, failed = 0;
        var tasks = new List<Task>();

        foreach (var code in codes)
        {
            if (cts.IsCancellationRequested) break;

            var task = ConnectStation(code, logDir, cts.Token)
                .ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result)
                        Interlocked.Increment(ref connected);
                    else
                        Interlocked.Increment(ref failed);
                });

            tasks.Add(task);
            await Task.Delay(30, cts.Token);
        }

        await Task.WhenAll(tasks);

        Console.WriteLine($"\n=== Bağlantı tamamlandı ===");
        Console.WriteLine($"Başarılı: {connected}");
        Console.WriteLine($"Başarısız: {failed}");

        if (connected > 0)
        {
            Console.WriteLine($"\n{connected} istasyon arka planda çalışıyor.");
            Console.WriteLine("Durdurmak için Ctrl+C");
            try { await Task.Delay(Timeout.Infinite, cts.Token); }
            catch (TaskCanceledException) { }
        }

        foreach (var cp in _stations.Values)
            try { await cp.DisconnectAsync(); } catch { }
        foreach (var w in _logWriters.Values)
            try { w.Dispose(); } catch { }
    }

    private static async Task<bool> ConnectStation(string code, string logDir, CancellationToken ct)
    {
        try
        {
            var logPath = Path.Combine(logDir, $"{code}.log");
            var logWriter = new StreamWriter(logPath, append: true, encoding: UTF8Encoding.UTF8) { AutoFlush = true };

            var settings = new ChargePointSettings
            {
                CentralSystemUrl = "ws://localhost:9000",
                ChargePointId = code,
                AutoBootOnConnect = true,
                AutoMeterValues = true
            };

            var cp = new ChargePoint(settings);
            var state = new SessionState();

            cp.Log += entry =>
            {
                var msg = entry?.ToString() ?? "";
                logWriter.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}");
            };

            cp.ConnectionStateChanged += isConnected =>
            {
                logWriter.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {(isConnected ? "Bağlandı" : "Bağlantı kesildi")}");
            };

            cp.Notification += msg =>
            {
                logWriter.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [!] {msg}");
            };

            await cp.ConnectAsync();

            _stations[code] = cp;
            _logWriters[code] = logWriter;
            _states[code] = state;

            // Pipe sunucusu başlat
            var pipeTask = Task.Run(async () =>
            {
                try
                {
                    await RunPipeServer(code, cp, state, logWriter, ct);
                }
                catch (Exception ex)
                {
                    logWriter.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] PIPE HATA: {ex.Message}");
                }
            });

            Console.WriteLine($"[{code}] Bağlandı + pipe başlatıldı");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[{code}] HATA: {ex.Message}");
            return false;
        }
    }

    private static async Task RunPipeServer(string stationCode, ChargePoint cp, SessionState state, StreamWriter logWriter, CancellationToken ct)
    {
        var pipeName = PipePrefix + stationCode;
        logWriter.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] PIPE: {pipeName} dinlemeye başlandı");

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct);

                var buf = new byte[65536];
                var sb = new StringBuilder();
                while (server.IsConnected)
                {
                    var read = await server.ReadAsync(buf, ct);
                    if (read == 0) break;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, read));
                    if (sb.ToString().Contains('\n')) break;
                }

                var reqStr = sb.ToString().Trim();
                if (string.IsNullOrEmpty(reqStr)) continue;

                var req = JsonSerializer.Deserialize<Req>(reqStr);
                if (req is null) continue;

                var response = await HandlePipeCommand(cp, state, req);

                var respBytes = Encoding.UTF8.GetBytes(response + "\n");
                if (server.IsConnected)
                {
                    await server.WriteAsync(respBytes);
                    await server.FlushAsync();
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private static async Task<string> HandlePipeCommand(ChargePoint cp, SessionState state, Req req)
    {
        switch (req.cmd.ToLowerInvariant())
        {
            case "sendraw":
                return await SendRawFromDb(cp, req.json, state);
            default:
                return $"Bilinmeyen komut: {req.cmd}\n";
        }
    }

    private static async Task<string> SendRawFromDb(ChargePoint cp, string? json, SessionState state)
    {
        if (!cp.IsConnected) return "Bağlı değil.\n";
        if (string.IsNullOrEmpty(json)) return "json boş.\n";

        var sepIdx = json.IndexOf('|');
        if (sepIdx < 0) return "Ayraç bulunamadı.\n";

        var action = json[..sepIdx].Trim();
        var payload = json[(sepIdx + 1)..].Trim();

        try
        {
            if (state.TransactionId > 0 &&
                (action.Equals("MeterValues", StringComparison.OrdinalIgnoreCase) ||
                 action.Equals("StopTransaction", StringComparison.OrdinalIgnoreCase)))
            {
                payload = InjectTransactionId(payload, state.TransactionId);
            }

            var response = await cp.SendRawAsync(action, payload);

            // StartTransaction yanıtından transaction_id'yi state'e kaydet
            if (action.Equals("StartTransaction", StringComparison.OrdinalIgnoreCase))
            {
                var txId = ExtractTransactionIdFromResponse(response);
                if (txId > 0) state.TransactionId = txId;
            }

            // StopTransaction'dan sonra state'i temizle
            if (action.Equals("StopTransaction", StringComparison.OrdinalIgnoreCase))
            {
                state.TransactionId = 0;
            }

            return response ?? "OK";
        }
        catch (Exception ex)
        {
            return $"Hata: {ex.Message}\n";
        }
    }

    private static int ExtractTransactionIdFromResponse(string? response)
    {
        if (string.IsNullOrEmpty(response)) return 0;
        try
        {
            var idx = response.IndexOf("transactionId");
            if (idx < 0) return 0;
            var start = response.IndexOf(':', idx) + 1;
            var end = response.IndexOfAny(new[] { ',', '}' }, start);
            if (end < 0) end = response.Length;
            if (int.TryParse(response[start..end].Trim(), out var txId)) return txId;
        }
        catch { }
        return 0;
    }

    private static string InjectTransactionId(string payload, int transactionId)
    {
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(payload) as System.Text.Json.Nodes.JsonObject;
            if (node is null) return payload;
            node["transactionId"] = transactionId;
            return node.ToJsonString();
        }
        catch { return payload; }
    }

    private record Req(string cmd, string? json);
}
