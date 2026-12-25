using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using MySqlConnector;

var connStr = "server=10.200.200.222;port=3306;user id=charging;password=5d4127ef64c604d55bc51d71ce733c88;database=CV_Charging_ProdDB;MaximumPoolSize=10;MinimumPoolSize=0;ConnectionIdleTimeout=30";
var pipePrefix = "cv_sim_";

Console.WriteLine("Veritabanına bağlanılıyor...");
await using var conn = new MySqlConnection(connStr);
await conn.OpenAsync();
Console.WriteLine("DB OK.");

Console.WriteLine("Mesajlar çekiliyor (Id sırası)...");
await using var cmd = new MySqlCommand(
    @"SELECT StationCode, Message, MessageType 
      FROM Websocket_log 
      WHERE CreatedTime >= '2026-09-01' AND CreatedTime < '2026-09-11' 
      AND MessageType IN ('StartTransaction', 'StopTransaction')
      ORDER BY Id", conn);
await using var reader = await cmd.ExecuteReaderAsync();

var allMessages = new List<(string StationCode, string Message, string Type)>();
while (await reader.ReadAsync())
    allMessages.Add((reader.GetString(0).Trim(), reader.GetString(1).Trim(), reader.GetString(2).Trim()));

Console.WriteLine($"{allMessages.Count} mesaj. Başlıyor!");

var lastTxIds = new Dictionary<string, int>();
int success = 0, fail = 0;

foreach (var (stationCode, msg, type) in allMessages)
{
    try
    {
        string payload = msg;

        if (type == "StopTransaction" && lastTxIds.TryGetValue(stationCode, out var txId) && txId > 0)
            payload = InjectTransactionId(payload, txId);

        var pipeName = pipePrefix + stationCode;
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        client.Connect(3000);

        var cmdName = type == "StartTransaction" ? "StartTransaction" :
                      type == "StopTransaction" ? "StopTransaction" : "MeterValues";
        var req = JsonSerializer.Serialize(new { cmd = "sendraw", json = $"{cmdName}|{payload}" });

        var bytes = Encoding.UTF8.GetBytes(req + "\n");
        await client.WriteAsync(bytes);
        await client.FlushAsync();

        var buf = new byte[4096];
        var read = await client.ReadAsync(buf);
        var response = Encoding.UTF8.GetString(buf, 0, read).Trim();

        if (type == "StartTransaction")
        {
            var newTxId = ExtractTransactionId(response);
            if (newTxId > 0) lastTxIds[stationCode] = newTxId;
        }

        client.Close();
        success++;
        Console.Write(".");
    }
    catch
    {
        fail++;
        Console.Write("X");
    }

    if ((success + fail) % 100 == 0)
        Console.Write($" [{success}/{fail}]");
}

Console.WriteLine();
Console.WriteLine($"=== Tamamlandı ===");
Console.WriteLine($"Başarılı: {success}");
Console.WriteLine($"Başarısız: {fail}");

static int ExtractTransactionId(string json)
{
    try
    {
        var idx = json.IndexOf("transactionId");
        if (idx < 0) return 0;
        var start = json.IndexOf(':', idx) + 1;
        var end = json.IndexOfAny(new[] { ',', '}' }, start);
        if (end < 0) end = json.Length;
        if (int.TryParse(json[start..end].Trim(), out var txId)) return txId;
    }
    catch { }
    return 0;
}

static string InjectTransactionId(string json, int txId)
{
    try
    {
        if (json.StartsWith("["))
        {
            var arr = JsonSerializer.Deserialize<JsonElement[]>(json);
            if (arr.Length >= 4 && arr[3].ValueKind == JsonValueKind.Object)
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arr[3].GetRawText());
                dict["transactionId"] = JsonSerializer.Deserialize<JsonElement>(txId.ToString());
                return JsonSerializer.Serialize(new object[] { arr[0], arr[1], arr[2], dict });
            }
        }
        else
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
            dict["transactionId"] = JsonSerializer.Deserialize<JsonElement>(txId.ToString());
            return JsonSerializer.Serialize(dict);
        }
    }
    catch { }
    return json;
}
