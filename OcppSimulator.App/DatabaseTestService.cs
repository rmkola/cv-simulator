using System.Data;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MySqlConnector;
using Ocpp.Core.Protocol;

namespace OcppSimulator.App;

/// <summary>One row of the WebSocket log table (column names resolved from the live schema).</summary>
public sealed class WebsocketLogRow
{
    public long Id { get; init; }
    public DateTime? CreatedTime { get; init; }
    public string? MessageType { get; init; }
    public string? StationCode { get; init; }
    public string? Message { get; init; }
    public string? Response { get; init; }

    /// <summary>Value of a direction-ish column, if the table has one (used as a hint only).</summary>
    public string? Direction { get; init; }
}

/// <summary>What one transaction lookup found: its Id range and the station it ran on.</summary>
public sealed record TransactionLookup(
    long StartId, long EndId, string StationCode, int TransactionRowCount, int RangeRowCount);

/// <summary>
/// Reads recorded OCPP traffic out of the central system's MySQL <c>Websocket_log</c> table for the
/// database replay test. Column names are resolved from the live schema (case-insensitive, with common
/// aliases), so small naming differences between environments do not break the queries.
/// </summary>
public sealed class DatabaseTestService
{
    private static readonly Regex TableNamePattern = new("^[A-Za-z0-9_]+$", RegexOptions.Compiled);

    // Logical name -> candidate column names (first match found in the real schema wins).
    private static readonly (string Logical, string[] Aliases)[] ColumnDefs =
    {
        ("Id",          new[] { "Id", "LogId", "RowId", "log_id" }),
        ("TransactionId", new[] { "TransactionId", "TxId", "Transaction", "transaction_id", "tx_id" }),
        ("StationCode", new[] { "StationCode", "Station", "ChargePointId", "station_code", "charge_point_id" }),
        ("MessageType", new[] { "MessageType", "MsgType", "Type", "message_type", "msg_type" }),
        ("Message",     new[] { "Message", "Msg", "Request", "Payload", "message", "msg" }),
        ("Response",    new[] { "Response", "Resp", "Result", "Reply", "response" }),
        ("CreatedTime", new[] { "CreatedTime", "CreatedAt", "CreateTime", "Timestamp", "LogTime", "created_time", "created_at" }),
        ("Direction",   new[] { "Direction", "Yon", "Yön", "Sender", "From", "Flow", "direction" }),
    };

    public async Task TestConnectionAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct);
    }

    /// <summary>
    /// Loads the rows to replay for a transaction: first finds the transaction's Id range and station
    /// code, then returns every row of that station inside the range, ordered by Id. Per the spec, the
    /// station code is taken from a StartTransaction row when one exists, else from the first row.
    /// </summary>
    public async Task<(TransactionLookup Lookup, IReadOnlyList<WebsocketLogRow> Rows)> LoadAsync(
        string connectionString, string tableName, string transactionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Bağlantı dizesi boş.");
        if (string.IsNullOrWhiteSpace(transactionId))
            throw new InvalidOperationException("transactionId boş.");
        if (!TableNamePattern.IsMatch(tableName))
            throw new InvalidOperationException($"Geçersiz tablo adı: '{tableName}'.");

        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct);

        var actual = await GetColumnsAsync(conn, tableName, ct);
        var col = ResolveColumns(actual);

        // 1) The transaction's own rows -> Id range + station code.
        var txRows = await QueryRowsAsync(conn, tableName, col,
            $"{Q(col["TransactionId"])} = @tid",
            new[] { ("@tid", (object)transactionId) }, ct);

        if (txRows.Count == 0)
            throw new InvalidOperationException($"'{transactionId}' transaction'ı '{tableName}' tablosunda bulunamadı.");

        var startId = txRows.Min(r => r.Id);
        var endId = txRows.Max(r => r.Id);
        var stationCode = txRows
            .FirstOrDefault(r => r.MessageType?.Contains("StartTransaction", StringComparison.OrdinalIgnoreCase) == true)
            ?.StationCode
            ?? txRows[0].StationCode;

        if (string.IsNullOrWhiteSpace(stationCode))
            throw new InvalidOperationException("StationCode bulunamadı (kayıtlarda boş).");

        // StartTransaction mesajından connector_id ve id_tag'yi çıkar
        var connectorId = ExtractConnectorId(txRows);
        var startIdTag = ExtractIdTag(txRows);

        // 2) Every row of that station inside the range, ordered by Id.
        var rangeRows = await QueryRowsAsync(conn, tableName, col,
            $"{Q(col["Id"])} BETWEEN @min AND @max AND {Q(col["StationCode"])} = @station",
            new[] { ("@min", (object)startId), ("@max", (object)endId), ("@station", (object)stationCode) }, ct);

        // Filtreleme: connector_id varsa ona göre, yoksa id_tag'e göre
        // StatusNotification her zaman dahil edilir
        rangeRows = FilterRows(rangeRows, connectorId, startIdTag);

        // 3) Expand the range to include the Available StatusNotification after StopTransaction.
        var expandedEndId = await ExpandToAvailableStatusAsync(conn, tableName, col, stationCode, endId, connectorId, txRows, ct);
        if (expandedEndId > endId)
        {
            endId = expandedEndId;
            rangeRows = await QueryRowsAsync(conn, tableName, col,
                $"{Q(col["Id"])} BETWEEN @min AND @max AND {Q(col["StationCode"])} = @station",
                new[] { ("@min", (object)startId), ("@max", (object)endId), ("@station", (object)stationCode) }, ct);
            rangeRows = FilterRows(rangeRows, connectorId, startIdTag);
        }

        var lookup = new TransactionLookup(startId, endId, stationCode, txRows.Count, rangeRows.Count);
        return (lookup, rangeRows);
    }

    // ---------------------------------------------------------------- schema & queries

    private static async Task<string[]> GetColumnsAsync(MySqlConnection conn, string table, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand($"SELECT * FROM {Q(table)} LIMIT 1", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var names = new string[reader.FieldCount];
        for (int i = 0; i < reader.FieldCount; i++)
            names[i] = reader.GetName(i);
        return names;
    }

    /// <summary>Maps logical names to the actual column names found in the table (case-insensitive).
    /// Direction is optional: if the table has no direction-ish column the entry is simply omitted.</summary>
    private static Dictionary<string, string> ResolveColumns(IReadOnlyList<string> actual)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (logical, aliases) in ColumnDefs)
        {
            var match = aliases.FirstOrDefault(a =>
                actual.Any(c => string.Equals(c, a, StringComparison.OrdinalIgnoreCase)));
            if (match is null)
            {
                if (logical == "Direction")
                    continue; // Direction kolonu opsiyoneldir
                throw new InvalidOperationException(
                    $"'{logical}' sütunu tabloda bulunamadı. Bulunan sütunlar: {string.Join(", ", actual)}");
            }
            resolved[logical] = actual.First(c => string.Equals(c, match, StringComparison.OrdinalIgnoreCase));
        }
        return resolved;
    }

    private static async Task<List<WebsocketLogRow>> QueryRowsAsync(
        MySqlConnection conn, string table, IReadOnlyDictionary<string, string> col,
        string where, IReadOnlyList<(string Name, object Value)> parameters, CancellationToken ct)
    {
        var sql = $"SELECT * FROM {Q(table)} WHERE {where} ORDER BY {Q(col["Id"])}";
        var rows = new List<WebsocketLogRow>();

        await using var cmd = new MySqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var ord = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < reader.FieldCount; i++)
            ord[reader.GetName(i)] = i;

        while (await reader.ReadAsync(ct))
            rows.Add(ReadRow(reader, ord, col));

        return rows;
    }

    private static WebsocketLogRow ReadRow(
        IDataRecord reader, IReadOnlyDictionary<string, int> ord, IReadOnlyDictionary<string, string> col)
    {
        string? Str(string logical) =>
            col.TryGetValue(logical, out var colName) &&
            ord.TryGetValue(colName, out var i) && !reader.IsDBNull(i)
                ? Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)
                : null;

        long id = 0;
        if (ord.TryGetValue(col["Id"], out var idIdx) && !reader.IsDBNull(idIdx))
            long.TryParse(Convert.ToString(reader.GetValue(idIdx), CultureInfo.InvariantCulture), out id);

        DateTime? created = null;
        if (ord.TryGetValue(col["CreatedTime"], out var timeIdx) && !reader.IsDBNull(timeIdx))
        {
            var v = reader.GetValue(timeIdx);
            if (v is DateTime dt) created = dt;
            else if (v is DateTimeOffset dto) created = dto.DateTime;
            else if (DateTime.TryParse(Str("CreatedTime"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                created = parsed;
        }

        return new WebsocketLogRow
        {
            Id = id,
            CreatedTime = created,
            MessageType = Str("MessageType"),
            StationCode = Str("StationCode"),
            Message = Str("Message"),
            Response = Str("Response"),
            Direction = Str("Direction"),
        };
    }

    /// <summary>
    /// After StopTransaction, searches for the next StatusNotification with "Available" status
    /// for the same station and expands endId to include it (and all rows in between).
    /// </summary>
    private static async Task<long> ExpandToAvailableStatusAsync(
        MySqlConnection conn, string table, IReadOnlyDictionary<string, string> col,
        string stationCode, long currentEndId, int? connectorId,
        IReadOnlyList<WebsocketLogRow> txRows, CancellationToken ct)
    {
        var stopRow = txRows.LastOrDefault(r =>
            r.MessageType?.Contains("StopTransaction", StringComparison.OrdinalIgnoreCase) == true);
        if (stopRow is null)
            return currentEndId;

        // MessageType = 'StatusNotification' AND Message LIKE '%Available%'
        var availRow = (await QueryRowsAsync(conn, table, col,
            $"{Q(col["Id"])} > @after AND {Q(col["StationCode"])} = @station AND " +
            $"{Q(col["MessageType"])} = @sn AND {Q(col["Message"])} LIKE @avail",
            new[] {
                ("@after", (object)currentEndId),
                ("@station", (object)stationCode),
                ("@sn", (object)("StatusNotification")),
                ("@avail", (object)("%Available%")),
            }, ct)).FirstOrDefault();

        if (availRow is not null &&
            (connectorId is null || MessageHasConnectorId(availRow.Message ?? "", connectorId.Value)))
            return availRow.Id;

        return currentEndId;
    }

    /// <summary>Extracts connector_id from the StartTransaction message in txRows.</summary>
    private static int? ExtractConnectorId(IReadOnlyList<WebsocketLogRow> txRows)
    {
        var startRow = txRows.FirstOrDefault(r =>
            r.MessageType?.Contains("StartTransaction", StringComparison.OrdinalIgnoreCase) == true);
        if (startRow?.Message is null) return null;
        try
        {
            var node = JsonNode.Parse(startRow.Message);
            if (node is null) return null;
            return node["connector_id"]?.GetValue<int>() ?? node["connectorId"]?.GetValue<int>();
        }
        catch { return null; }
    }

    /// <summary>Extracts id_tag from the StartTransaction message in txRows.</summary>
    private static string? ExtractIdTag(IReadOnlyList<WebsocketLogRow> txRows)
    {
        var startRow = txRows.FirstOrDefault(r =>
            r.MessageType?.Contains("StartTransaction", StringComparison.OrdinalIgnoreCase) == true);
        if (startRow?.Message is null) return null;
        try
        {
            var node = JsonNode.Parse(startRow.Message);
            if (node is null) return null;
            return node["id_tag"]?.GetValue<string>() ?? node["idTag"]?.GetValue<string>();
        }
        catch { return null; }
    }

    /// <summary>Filters rows: connector_id varsa ona göre, yoksa id_tag'e göre.
    /// StatusNotification her zaman dahil edilir.</summary>
    private static List<WebsocketLogRow> FilterRows(
        List<WebsocketLogRow> rows, int? connectorId, string? idTag)
    {
        return rows.Where(r =>
        {
            // Message null veya boşsa dahil et
            if (string.IsNullOrWhiteSpace(r.Message))
                return true;
            // connector_id varsa ona göre filtrele (StatusNotification dahil hepsi)
            if (connectorId is not null)
                return MessageHasConnectorId(r.Message, connectorId.Value);
            // connector_id yoksa id_tag'e göre filtrele
            if (!string.IsNullOrWhiteSpace(idTag))
                return MessageHasIdTag(r.Message, idTag);
            // Hiçbir filtre yoksa dahil et
            return true;
        }).ToList();
    }

    /// <summary>Checks if a message's JSON payload contains the given connector_id.
    /// Also checks ConnectorOrder / connector_order (Authorize tipi mesajlarda kullanılır).</summary>
    private static bool MessageHasConnectorId(string message, int connectorId)
    {
        try
        {
            var payload = ExtractPayload(message);
            if (payload is null) return true;
            // connector_id / connectorId kontrolü
            var cid = payload["connector_id"]?.GetValue<int>()
                      ?? payload["connectorId"]?.GetValue<int>();
            if (cid is not null)
                return cid == connectorId;
            // ConnectorOrder / connector_order kontrolü (Authorize)
            var co = payload["ConnectorOrder"]?.GetValue<int>()
                     ?? payload["connector_order"]?.GetValue<int>();
            if (co is not null)
                return co == connectorId;
            // Hiçbiri yoksa dahil et
            return true;
        }
        catch { return true; }
    }

    /// <summary>Checks if a message's JSON payload contains the given id_tag.</summary>
    private static bool MessageHasIdTag(string message, string idTag)
    {
        try
        {
            var payload = ExtractPayload(message);
            if (payload is null) return true;
            var tag = payload["id_tag"]?.GetValue<string>() ?? payload["idTag"]?.GetValue<string>();
            return string.IsNullOrEmpty(tag) ||
                   string.Equals(tag, idTag, StringComparison.OrdinalIgnoreCase);
        }
        catch { return true; }
    }

    /// <summary>Extracts the payload from an OCPP-J frame, or args from wrapper, or root as-is.</summary>
    private static JsonNode? ExtractPayload(string message)
    {
        var root = JsonNode.Parse(message);
        if (root is null) return null;
        // OCPP-J CALL frame: [2, id, action, payload]
        if (root is JsonArray arr && arr.Count >= 4 &&
            arr[0] is JsonValue v && v.TryGetValue<int>(out var t) && t == 2)
            return arr[3];
        // Wrapper format: {"method":..., "args":{...}}
        if (root is JsonObject obj && obj.TryGetPropertyValue("args", out var args) && args is JsonObject)
            return args;
        return root;
    }

    private static string Q(string identifier) => $"`{identifier}`";
}

/// <summary>Helpers shared by the replay tab: direction inference, message parsing, response comparison.</summary>
public static class DatabaseReplayHelpers
{
    public enum Direction
    {
        Auto,
        ServerToChargePoint,
        ChargePointToServer,
    }

    /// <summary>Replay direction labels in combo order (must match the enum values above).</summary>
    public static readonly string[] DirectionLabels =
    {
        "Otomatik (aksiyondan)",
        "CS→CP (sunucu → cihaz)",
        "CP→CS (cihaz → sunucu)",
    };

    /// <summary>OCPP actions a Charge Point initiates itself; everything else is treated as server-initiated.</summary>
    private static readonly HashSet<string> CpToCsActions = new(StringComparer.OrdinalIgnoreCase)
    {
        Ocpp.Core.Messages.OcppAction.Authorize,
        Ocpp.Core.Messages.OcppAction.BootNotification,
        Ocpp.Core.Messages.OcppAction.DataTransfer,
        Ocpp.Core.Messages.OcppAction.DiagnosticsStatusNotification,
        Ocpp.Core.Messages.OcppAction.FirmwareStatusNotification,
        Ocpp.Core.Messages.OcppAction.Heartbeat,
        Ocpp.Core.Messages.OcppAction.MeterValues,
        Ocpp.Core.Messages.OcppAction.StartTransaction,
        Ocpp.Core.Messages.OcppAction.StatusNotification,
        Ocpp.Core.Messages.OcppAction.StopTransaction,
    };

    /// <summary>
    /// Decides whether a logged message was sent by the central system or by the charge point.
    /// An explicit override always wins; otherwise a direction-ish column value is honored when it is
    /// unambiguous, and the final fallback is the OCPP action name.
    /// </summary>
    public static Direction ResolveDirection(WebsocketLogRow row, Direction overrideDir)
    {
        if (overrideDir != Direction.Auto)
            return overrideDir;

        if (!string.IsNullOrWhiteSpace(row.Direction))
        {
            var v = row.Direction.ToLowerInvariant();
            var hasCs = v.Contains("cs", StringComparison.Ordinal);
            var hasCp = v.Contains("cp", StringComparison.Ordinal);
            if (hasCs && hasCp)
                return v.IndexOf("cs", StringComparison.Ordinal) < v.IndexOf("cp", StringComparison.Ordinal)
                    ? Direction.ServerToChargePoint
                    : Direction.ChargePointToServer;
            if (v.Contains("server") || v.Contains("sunucu"))
                return Direction.ServerToChargePoint;
            if (v.Contains("client") || v.Contains("cihaz") || v.Contains("istasyon") || v.Contains("station"))
                return Direction.ChargePointToServer;
        }

        var action = row.MessageType?.Trim() ?? "";
        return CpToCsActions.Contains(action) ? Direction.ChargePointToServer : Direction.ServerToChargePoint;
    }

    /// <summary>
    /// Splits a logged message into (action, payload). Accepts a full OCPP-J CALL frame
    /// (<c>[2, id, action, payload]</c>) or a bare JSON payload where the action comes from the
    /// MessageType column. Returns false when the message cannot be used.
    /// </summary>
    public static bool TryParseCall(string? message, string? messageType, out string action, out string payloadJson)
    {
        action = "";
        payloadJson = "";
        if (string.IsNullOrWhiteSpace(message))
            return false;

        try
        {
            var frame = OcppJson.ParseFrame(message);
            if (frame.MessageType == MessageType.Call)
            {
                action = frame.Action ?? messageType?.Trim() ?? "";
                payloadJson = frame.Payload?.ToJsonString() ?? "{}";
                return !string.IsNullOrEmpty(action);
            }
            return false; // a stored CALLRESULT/CALLERROR has nothing to send
        }
        catch { /* not a frame — fall through to bare payload */ }

        try
        {
            if (JsonNode.Parse(message) is not null)
            {
                action = messageType?.Trim() ?? "";
                payloadJson = message;
                return !string.IsNullOrEmpty(action);
            }
        }
        catch { /* not JSON at all */ }
        return false;
    }

    /// <summary>
    /// Compares a freshly received response with the stored one. Values are normalized first: a stored
    /// value that is a whole CALLRESULT frame <c>[3, id, payload]</c> is reduced to its payload, so both
    /// storage styles compare equal. Returns whether they match and how they were compared.
    /// </summary>
    public static (bool Matches, string Note) CompareResponses(string? stored, string? received)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return (false, "kayıtlı cevap yok");
        if (string.IsNullOrWhiteSpace(received))
            return (false, "cevap alınamadı");

        var s = NormalizePayload(stored);
        var r = NormalizePayload(received);
        if (s is null || r is null)
            return (string.Equals(stored.Trim(), received.Trim(), StringComparison.OrdinalIgnoreCase), "metin");

        return (JsonNode.DeepEquals(s, r), "JSON");
    }

    private static JsonNode? NormalizePayload(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is JsonArray arr && arr.Count >= 3 &&
                arr[0] is JsonValue v && v.TryGetValue<int>(out var type) && type == (int)MessageType.CallResult)
                return arr[2];
            return node;
        }
        catch { return null; }
    }

    /// <summary>Collapses JSON onto one line and caps its length so grid cells stay readable.</summary>
    public static string Compact(string? text, int maxLength = 600)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var collapsed = string.Join(" ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
        return collapsed.Length <= maxLength ? collapsed : collapsed[..maxLength] + " …";
    }
}
