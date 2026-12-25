using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using Ocpp.Core.Domain;
using Ocpp.Core.Messages;
using Ocpp.Core.Protocol;
using Ocpp.Core.Simulation;
using Ocpp.Core.Types;

namespace OcppSimulator.App;

/// <summary>
/// Her istasyon için ayrı session. OCPP.Core ChargePoint kullanır.
/// Heartbeat otomatik yönetilir (BootNotification yanıtındaki interval ile).
/// IPC: named pipe üzerinden komut/gönder.
/// </summary>
public static class ConsoleSession
{
    private static readonly string PipePrefix = "cv_sim_";
    private static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "OcppSimulator", "logs");

    public static async Task<int> Run(string stationCode, string[] args)
    {
        Directory.CreateDirectory(LogDir);
        var pipeName = PipePrefix + stationCode;

        // --list: log dosyasından oku
        if (args.Length > 0 && args[0] == "--list")
        {
            var count = args.Length > 1 && int.TryParse(args[1], out var c) ? c : 50;
            var logFile = Path.Combine(LogDir, $"{stationCode}.log");
            if (File.Exists(logFile))
            {
                var lines = await File.ReadAllLinesAsync(logFile);
                foreach (var line in lines.TakeLast(count))
                    Console.WriteLine(line);
                return 0;
            }
            Console.WriteLine($"[{stationCode}] Log bulunamadı.");
            return 1;
        }

        // Var olan session'a komut gönder
        if (await SendToSession(pipeName, stationCode, args))
            return 0;

        // Session yok, "exit" ise çık
        if (args.Length > 0 && args[0].Equals("exit", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"[{stationCode}] Oturum bulunamadı.");
            return 0;
        }

        // Yeni session başlat
        return await StartSession(stationCode, args, pipeName);
    }

    private static async Task<bool> SendToSession(string pipeName, string stationCode, string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
            client.Connect(3000); // 3 saniye timeout

            var cmd = args.Length > 0 ? args[0] : "status";
            var json = args.Length > 1 ? args[1] : null;
            var req = System.Text.Json.JsonSerializer.Serialize(new { cmd, json });
            var bytes = Encoding.UTF8.GetBytes(req + "\n");
            await client.WriteAsync(bytes);
            await client.FlushAsync();

            var buf = new byte[65536];
            var sb = new StringBuilder();
            while (client.IsConnected)
            {
                var read = await client.ReadAsync(buf);
                if (read == 0) break;
                sb.Append(Encoding.UTF8.GetString(buf, 0, read));
                if (sb.ToString().Contains('\n')) break;
            }

            var resp = sb.ToString().Trim();
            if (!string.IsNullOrEmpty(resp))
            {
                Console.Write(resp);
                return true;
            }
        }
        catch { }
        return false;
    }

    private static async Task<int> StartSession(string stationCode, string[] args, string pipeName)
    {
        var exe = Environment.ProcessPath ?? "";
        if (string.IsNullOrEmpty(exe)) { Console.WriteLine("EXE bulunamadı."); return 1; }

        // Arka plan process başlat
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"--session-server {stationCode}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var proc = System.Diagnostics.Process.Start(psi);
        if (proc is null) { Console.WriteLine("Process başlatılamadı."); return 1; }

        await Task.Delay(800);

        // İlk komutu gönder
        var cmd = args.Length > 0 ? args[0] : "";
        var json = args.Length > 1 ? args[1] : null;

        if (cmd.Equals("exit", StringComparison.OrdinalIgnoreCase))
        {
            await SendToSession(pipeName, stationCode, new[] { "exit" });
            return 0;
        }

        var sendArgs = string.IsNullOrEmpty(cmd) ? Array.Empty<string>() : args;
        if (!await SendToSession(pipeName, stationCode, sendArgs))
        {
            Console.WriteLine($"[{stationCode}] Oturum henüz hazır değil, biraz bekle...");
            await Task.Delay(1000);
            await SendToSession(pipeName, stationCode, sendArgs);
        }

        return 0;
    }

    /// <summary>
    /// Arka plan session process. ChargePoint ile OCPP bağlantısını canlı tutar.
    /// Heartbeat otomatik gönderilir.
    /// </summary>
    public static async Task RunServer(string stationCode)
    {
        var pipeName = PipePrefix + stationCode;
        var logFile = Path.Combine(LogDir, $"{stationCode}.log");
        Directory.CreateDirectory(LogDir);

        // ChargePoint ayarları
        var settings = SettingsStore.Load();
        settings.CentralSystemUrl = "ws://localhost:9000";
        settings.ChargePointId = stationCode;
        settings.AutoBootOnConnect = true;
        settings.AutoMeterValues = false;
        settings.NumberOfConnectors = 2;

        var cp = new ChargePoint(settings);
        var cts = new CancellationTokenSource();
        var sessionLog = new ConcurrentQueue<string>();
        var state = new SessionState(); // transaction, meter, vs.

        void Log(string msg)
        {
            var line = $"{DateTime.Now:HH:mm:ss.fff} {msg}";
            sessionLog.Enqueue(line);
            try { File.AppendAllText(logFile, $"{DateTime.Now:O} {msg}\n"); } catch { }
        }

        cp.Log += entry =>
        {
            var arrow = entry.Direction == LogDirection.Outgoing ? ">>>" : "<<<";
            Log($"{arrow} {entry.Action}: {entry.Raw}");
        };
        cp.ConnectionStateChanged += connected =>
        {
            Log(connected ? "*** BAĞLANTI KURULDU ***" : "*** BAĞLANTI KESİLDİ ***");
        };
        cp.Notification += msg => Log($"[!] {msg}");

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { cts.Cancel(); };

        try
        {
            Log($"Bağlanılıyor: {cp.Settings.BuildUri()}");
            await cp.ConnectAsync(cts.Token);
            Log("Bağlantı kuruldu, heartbeat otomatik çalışıyor.");

            // Pipe command loop - her zaman dinlemede kal
            while (!cts.IsCancellationRequested)
            {
                using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(cts.Token);

                var buf = new byte[4096];
                var sb = new StringBuilder();
                while (server.IsConnected)
                {
                    var read = await server.ReadAsync(buf, cts.Token);
                    if (read == 0) break;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, read));
                    if (sb.ToString().Contains('\n')) break;
                }

                var reqStr = sb.ToString().Trim();
                if (string.IsNullOrEmpty(reqStr)) continue;

                var req = System.Text.Json.JsonSerializer.Deserialize<Req>(reqStr);
                if (req is null) continue;

                var response = await HandleCommand(cp, sessionLog, state, req);

                var respBytes = Encoding.UTF8.GetBytes(response + "\n");
                if (server.IsConnected)
                {
                    await server.WriteAsync(respBytes);
                    await server.FlushAsync();
                }

                Log($"CMD: {req.cmd} → yanıt gönderildi");

                if (req.cmd.Equals("exit", StringComparison.OrdinalIgnoreCase))
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log($"[FATAL] {ex.Message}"); }

        if (cp.IsConnected) await cp.DisconnectAsync();
        Log("Session kapatıldı.");
    }

    private static async Task<string> HandleCommand(ChargePoint cp, ConcurrentQueue<string> log, SessionState state, Req req)
    {
        switch (req.cmd.ToLowerInvariant())
        {
            case "exit":
                return "Oturum kapatılıyor...\n";

            case "status":
                return BuildStatus(cp, state);

            case "list":
                return BuildList(cp, log, state, req.json);

            case "disconnect":
                await cp.DisconnectAsync();
                return "Bağlantı kesildi.\n";

            case "reconnect":
                if (cp.IsConnected) return "Zaten bağlı.\n";
                await cp.ConnectAsync();
                return "Yeniden bağlanıldı.\n";

            // --- OCPP 1.6 CP→CS mesajları ---
            case "bootnotification":
                return await SendOcpp(cp, OcppAction.BootNotification, req.json, state);

            case "heartbeat":
                return await SendOcpp(cp, OcppAction.Heartbeat, req.json, state);

            case "authorize":
                return await SendOcpp(cp, OcppAction.Authorize, req.json ?? $"{{\"idTag\":\"{state.IdTag}\"}}", state);

            case "starttransaction":
                return await SendStartTransaction(cp, req.json, state);

            case "stoptransaction":
                return await SendStopTransaction(cp, req.json, state);

            case "statusnotification":
                return await SendOcpp(cp, OcppAction.StatusNotification, req.json ??
                    $"{{\"connectorId\":{state.ConnectorId},\"status\":\"Available\",\"errorCode\":\"NoError\"}}", state);

            case "metervalues":
                return await SendMeterValues(cp, req.json, state);

            case "sendraw":
                // sendraw <action> <json> - ham OCPP mesajı gönder
                return await SendRawFromDb(cp, req.json, state);

            case "datatransfer":
                return await SendOcpp(cp, OcppAction.DataTransfer, req.json ??
                    $"{{\"vendorId\":\"CW\",\"messageId\":\"test\",\"data\":\"hello\"}}", state);

            case "diagnosticsstatusnotification":
                return await SendOcpp(cp, OcppAction.DiagnosticsStatusNotification,
                    req.json ?? "{\"status\":\"Idle\"}", state);

            case "firmwarestatusnotification":
                return await SendOcpp(cp, OcppAction.FirmwareStatusNotification,
                    req.json ?? "{\"status\":\"Idle\"}", state);

            // --- Yardımcı komutlar ---
            case "plug":
                return await PlugIn(cp, req.json, state);

            case "unplug":
                return await Unplug(cp, req.json, state);

            case "setfault":
                return await SetFault(cp, req.json);

            default:
                return $"Bilinmeyen komut: {req.cmd}\n" +
                       "Komutlar: status, list, bootnotification, heartbeat, authorize, " +
                       "starttransaction, stoptransaction, statusnotification, metervalues, " +
                       "datatransfer, diagnosticsstatusnotification, firmwarestatusnotification, " +
                       "plug, unplug, setfault, disconnect, reconnect, exit\n";
        }
    }

    private static async Task<string> SendOcpp(ChargePoint cp, string action, string? json, SessionState state)
    {
        if (!cp.IsConnected)
            return "Bağlı değil. Önce 'reconnect' yazın.\n";

        try
        {
            var payload = string.IsNullOrEmpty(json) || json == "{}" ? "{}" : json;
            var response = await cp.SendRawAsync(action, payload);
            return $"→ {action} gönderildi\n← Yanıt: {(string.IsNullOrWhiteSpace(response) ? "(boş)" : response)}\n";
        }
        catch (Exception ex)
        {
            return $"Hata ({action}): {ex.Message}\n";
        }
    }

    /// <summary>Veritabanından gelen ham mesajı gönder. json formatı: "Action|{payload}"
    /// MeterValues ve StopTransaction'da state.TransactionId'yi otomatik ekler/érer.</summary>
    private static async Task<string> SendRawFromDb(ChargePoint cp, string? json, SessionState state)
    {
        if (!cp.IsConnected) return "Bağlı değil.\n";
        if (string.IsNullOrEmpty(json)) return "json boş. Format: sendraw Action|{payload}\n";

        var sepIdx = json.IndexOf('|');
        if (sepIdx < 0) return "Ayraç bulunamadı. Format: sendraw Action|{payload}\n";

        var action = json[..sepIdx].Trim();
        var payload = json[(sepIdx + 1)..].Trim();

        try
        {
            // transaction_id içeren mesajlarda state'deki transaction_id'yi kullan
            if (state.TransactionId > 0 &&
                (action.Equals("MeterValues", StringComparison.OrdinalIgnoreCase) ||
                 action.Equals("StopTransaction", StringComparison.OrdinalIgnoreCase)))
            {
                payload = InjectTransactionId(payload, state.TransactionId);
            }

            var response = await cp.SendRawAsync(action, payload);
            return $"→ {action} (txId:{state.TransactionId})\n";
        }
        catch (Exception ex)
        {
            return $"Hata ({action}): {ex.Message}\n";
        }
    }

    /// <summary>JSON payload'a transactionId enjekte et veya değiştir.</summary>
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

    private static async Task<string> SendStartTransaction(ChargePoint cp, string? json, SessionState state)
    {
        if (!cp.IsConnected) return "Bağlı değil.\n";

        // JSON'u parse et, eksikleri state'den doldur
        var payload = BuildStartTransactionPayload(json, state);
        try
        {
            var response = await cp.SendRawAsync(OcppAction.StartTransaction, payload);

            // Yanıttan transaction_id'yi parse et
            ExtractTransactionId(response, state);

            return $"→ StartTransaction gönderildi\n" +
                   $"  ConnectorId: {state.ConnectorId}\n" +
                   $"  IdTag: {state.IdTag}\n" +
                   $"  MeterStart: {state.MeterWh} Wh\n" +
                   $"  TransactionId: {state.TransactionId}\n" +
                   $"← Yanıt: {(string.IsNullOrWhiteSpace(response) ? "(boş)" : response)}\n";
        }
        catch (Exception ex)
        {
            return $"Hata (StartTransaction): {ex.Message}\n";
        }
    }

    private static async Task<string> SendStopTransaction(ChargePoint cp, string? json, SessionState state)
    {
        if (!cp.IsConnected) return "Bağlı değil.\n";

        var payload = BuildStopTransactionPayload(json, state);
        try
        {
            var response = await cp.SendRawAsync(OcppAction.StopTransaction, payload);

            // Transaction bitirildi, state'i temizle
            state.TransactionId = 0;
            state.IsCharging = false;

            return $"→ StopTransaction gönderildi\n← Yanıt: {(string.IsNullOrWhiteSpace(response) ? "(boş)" : response)}\n";
        }
        catch (Exception ex)
        {
            return $"Hata (StopTransaction): {ex.Message}\n";
        }
    }

    private static async Task<string> SendMeterValues(ChargePoint cp, string? json, SessionState state)
    {
        if (!cp.IsConnected) return "Bağlı değil.\n";

        // TransactionId varsa otomatik ekle
        var payload = BuildMeterValuesPayload(json, state);
        try
        {
            var response = await cp.SendRawAsync(OcppAction.MeterValues, payload);

            // sayaç değerini artır
            state.MeterWh += state.MeterIncrementWh;

            return $"→ MeterValues gönderildi\n" +
                   $"  TransactionId: {state.TransactionId}\n" +
                   $"  MeterWh: {state.MeterWh}\n" +
                   $"← Yanıt: {(string.IsNullOrWhiteSpace(response) ? "(boş)" : response)}\n";
        }
        catch (Exception ex)
        {
            return $"Hata (MeterValues): {ex.Message}\n";
        }
    }

    /// <summary>StartTransaction JSON'unu state bilgileriyle doldur.</summary>
    private static string BuildStartTransactionPayload(string? json, SessionState state)
    {
        if (!string.IsNullOrEmpty(json) && json != "{}")
        {
            // Manuel JSON verildi, state'den transactionId hariç her şeyi kullan
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject;
                if (node is not null)
                {
                    if (!node.TryGetPropertyValue("connectorId", out _)) node["connectorId"] = state.ConnectorId;
                    if (!node.TryGetPropertyValue("idTag", out _)) node["idTag"] = state.IdTag;
                    if (!node.TryGetPropertyValue("meterStart", out _)) node["meterStart"] = state.MeterWh;
                    if (!node.TryGetPropertyValue("timestamp", out _)) node["timestamp"] = DateTimeOffset.UtcNow.ToString("O");
                    return node.ToJsonString();
                }
            }
            catch { }
        }

        // Varsayılan: state'den inşa et
        return $"{{\"connectorId\":{state.ConnectorId},\"idTag\":\"{state.IdTag}\",\"meterStart\":{state.MeterWh},\"timestamp\":\"{DateTimeOffset.UtcNow:O}\"}}";
    }

    /// <summary>StopTransaction JSON'unu state bilgileriyle doldur.</summary>
    private static string BuildStopTransactionPayload(string? json, SessionState state)
    {
        if (!string.IsNullOrEmpty(json) && json != "{}")
        {
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject;
                if (node is not null)
                {
                    if (!node.TryGetPropertyValue("transactionId", out _)) node["transactionId"] = state.TransactionId;
                    if (!node.TryGetPropertyValue("meterStop", out _)) node["meterStop"] = state.MeterWh;
                    if (!node.TryGetPropertyValue("timestamp", out _)) node["timestamp"] = DateTimeOffset.UtcNow.ToString("O");
                    if (!node.TryGetPropertyValue("idTag", out _)) node["idTag"] = state.IdTag;
                    return node.ToJsonString();
                }
            }
            catch { }
        }

        return $"{{\"transactionId\":{state.TransactionId},\"idTag\":\"{state.IdTag}\",\"meterStop\":{state.MeterWh},\"timestamp\":\"{DateTimeOffset.UtcNow:O}\"}}";
    }

    /// <summary>MeterValues JSON'una transactionId'yi otomatik ekle.</summary>
    private static string BuildMeterValuesPayload(string? json, SessionState state)
    {
        if (!string.IsNullOrEmpty(json) && json != "{}")
        {
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject;
                if (node is not null)
                {
                    if (!node.TryGetPropertyValue("connectorId", out _)) node["connectorId"] = state.ConnectorId;

                    // TransactionId varsa ekle
                    if (state.TransactionId > 0 && !node.TryGetPropertyValue("transactionId", out _))
                        node["transactionId"] = state.TransactionId;

                    // MeterValue yoksa oluştur
                    if (!node.TryGetPropertyValue("meterValue", out _))
                    {
                        node["meterValue"] = System.Text.Json.Nodes.JsonNode.Parse(
                            $"[{{\"timestamp\":\"{DateTimeOffset.UtcNow:O}\",\"sampledValue\":[{{\"measurand\":\"Energy.Active.Import.Register\",\"value\":\"{state.MeterWh}\",\"unit\":\"Wh\"}},{{\"measurand\":\"Power.Active.Import\",\"value\":\"{state.PowerW}\",\"unit\":\"W\"}}]}}]");
                    }

                    return node.ToJsonString();
                }
            }
            catch { }
        }

        // Varsayılan: tam otomatik
        var txPart = state.TransactionId > 0 ? $",\"transactionId\":{state.TransactionId}" : "";
        return $"{{\"connectorId\":{state.ConnectorId}{txPart},\"meterValue\":[{{\"timestamp\":\"{DateTimeOffset.UtcNow:O}\",\"sampledValue\":[{{\"measurand\":\"Energy.Active.Import.Register\",\"value\":\"{state.MeterWh}\",\"unit\":\"Wh\"}},{{\"measurand\":\"Power.Active.Import\",\"value\":\"{state.PowerW}\",\"unit\":\"W\"}}]}}]}}";
    }

    /// <summary>StartTransaction yanıtından transaction_id'yi çıkar ve state'e kaydet.</summary>
    private static void ExtractTransactionId(string? responseJson, SessionState state)
    {
        if (string.IsNullOrWhiteSpace(responseJson)) return;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(responseJson);
            if (node is System.Text.Json.Nodes.JsonObject obj)
            {
                // Hem camelCase hem PascalCase hem snake_case destekle
                foreach (var key in new[] { "transactionId", "transaction_id", "TransactionId" })
                {
                    if (obj.TryGetPropertyValue(key, out var val))
                    {
                        if (val is System.Text.Json.Nodes.JsonValue jv && jv.TryGetValue<int>(out var txId))
                        {
                            state.TransactionId = txId;
                            state.IsCharging = true;
                            return;
                        }
                    }
                }
            }
        }
        catch { }
    }

    private static async Task<string> PlugIn(ChargePoint cp, string? json, SessionState state)
    {
        var id = ParseInt(json, "connectorId", state.ConnectorId);
        state.ConnectorId = id;
        await cp.PlugInAsync(id);
        return $"Konnektör {id} takıldı.\n";
    }

    private static async Task<string> Unplug(ChargePoint cp, string? json, SessionState state)
    {
        var id = ParseInt(json, "connectorId", state.ConnectorId);
        await cp.UnplugAsync(id);
        return $"Konnektör {id} çıkarıldı.\n";
    }

    private static async Task<string> SetFault(ChargePoint cp, string? json)
    {
        var id = ParseInt(json, "connectorId", 1);
        var error = ParseEnum(json, "errorCode", ChargePointErrorCode.NoError);
        await cp.SetFaultAsync(id, error);
        return $"Konnektör {id} hata: {error}\n";
    }

    private static string BuildStatus(ChargePoint cp, SessionState state)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"İstasyon:   {cp.Settings.ChargePointId}");
        sb.AppendLine($"URL:        {cp.Settings.CentralSystemUrl}");
        sb.AppendLine($"Bağlı:      {(cp.IsConnected ? "EVET" : "HAYIR")}");
        sb.AppendLine($"Boot:       {cp.LastBootStatus?.ToString() ?? "yok"}");
        sb.AppendLine($"Diagnostics:{cp.DiagnosticsStatus}");
        sb.AppendLine($"Firmware:   {cp.FirmwareStatus}");
        sb.AppendLine($"Konnektör:  {cp.Settings.NumberOfConnectors} adet");
        sb.AppendLine();
        sb.AppendLine("--- Oturum Durumu ---");
        sb.AppendLine($"  TransactionId:  {state.TransactionId}");
        sb.AppendLine($"  Charging:       {state.IsCharging}");
        sb.AppendLine($"  ConnectorId:    {state.ConnectorId}");
        sb.AppendLine($"  IdTag:          {state.IdTag}");
        sb.AppendLine($"  MeterWh:        {state.MeterWh}");
        sb.AppendLine($"  PowerW:         {state.PowerW}");
        sb.AppendLine($"  MeterIncrement: {state.MeterIncrementWh} Wh/tick");

        sb.AppendLine();
        sb.AppendLine("--- Konnektörler ---");
        foreach (var c in cp.Connectors.Where(x => x.Id != 0))
        {
            var tx = c.ActiveTransaction;
            var txInfo = tx is not null
                ? $"TX#{tx.TransactionId} [{tx.IdTag}] {tx.MeterStart}Wh→{c.MeterWh:F0}Wh"
                : "yok";
            sb.AppendLine($"  [{c.Id}] {c.Status} | Hata:{c.ErrorCode} | Kablo:{c.CablePluggedIn} | {c.MeterWh:F0}Wh | {txInfo}");
        }
        return sb.ToString();
    }

    private static string BuildList(ChargePoint cp, ConcurrentQueue<string> log, SessionState state, string? countStr)
    {
        var count = int.TryParse(countStr, out var c) ? c : 50;
        var sb = new StringBuilder();

        sb.AppendLine($"=== {cp.Settings.ChargePointId} Oturum ===");
        sb.AppendLine($"Bağlantı:  {(cp.IsConnected ? "✓ Bağlı" : "✗ Bağlı değil")}");
        sb.AppendLine($"URL:       {cp.Settings.CentralSystemUrl}");
        sb.AppendLine($"Boot:      {cp.LastBootStatus?.ToString() ?? "bekleniyor..."}");
        sb.AppendLine($"Diagnostics: {cp.DiagnosticsStatus}");
        sb.AppendLine($"Firmware:  {cp.FirmwareStatus}");
        sb.AppendLine();
        sb.AppendLine($"TransactionId: {state.TransactionId} | Charging: {state.IsCharging} | Meter: {state.MeterWh}Wh");

        sb.AppendLine();
        sb.AppendLine("--- Konnektörler ---");
        foreach (var conn in cp.Connectors.Where(x => x.Id != 0))
        {
            var tx = conn.ActiveTransaction;
            var txInfo = tx is not null
                ? $"TX#{tx.TransactionId} [{tx.IdTag}] {tx.MeterStart}Wh→{conn.MeterWh:F0}Wh ({(tx.IsActive ? "aktif" : "bitti")})"
                : "transaction yok";
            sb.AppendLine($"  [{conn.Id}] {conn.Status} | Hata:{conn.ErrorCode} | Kablo:{conn.CablePluggedIn} | {conn.MeterWh:F0}Wh | {txInfo}");
        }

        sb.AppendLine();
        sb.AppendLine("--- Yapılandırma ---");
        sb.AppendLine($"  HeartbeatInterval: {cp.Configuration.GetInt("HeartbeatInterval", 60)}s");
        sb.AppendLine($"  MeterValueSample:  {cp.Configuration.GetInt("MeterValueSampleInterval", 60)}s");
        sb.AppendLine($"  DefaultPower:      {cp.Settings.DefaultChargingPowerW}W");

        sb.AppendLine();
        sb.AppendLine($"--- Son {count} Log ---");
        foreach (var entry in log.ToArray().TakeLast(count))
            sb.AppendLine($"  {entry}");

        return sb.ToString();
    }

    private static int ParseInt(string? json, string key, int def)
    {
        if (string.IsNullOrEmpty(json)) return def;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json);
            if (node is System.Text.Json.Nodes.JsonObject obj && obj.TryGetPropertyValue(key, out var val))
                return val.GetValue<int>();
        }
        catch { }
        return def;
    }

    private static T ParseEnum<T>(string? json, string key, T def) where T : struct
    {
        if (string.IsNullOrEmpty(json)) return def;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json);
            if (node is System.Text.Json.Nodes.JsonObject obj && obj.TryGetPropertyValue(key, out var val))
                if (Enum.TryParse<T>(val.ToString(), true, out var r)) return r;
        }
        catch { }
        return def;
    }

    private sealed class Req
    {
        public string cmd { get; set; } = "";
        public string? json { get; set; }
    }
}
