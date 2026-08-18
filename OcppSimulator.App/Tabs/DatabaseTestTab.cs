using System.Text;
using System.Text.Json.Nodes;
using Ocpp.Core.Messages;
using OcppSimulator.App;

namespace OcppSimulator.App.Tabs;

/// <summary>
/// "Veritabanı Testi" — loads recorded OCPP traffic for one transaction from the central system's
/// MySQL <c>Websocket_log</c> table and replays it against the simulator:
/// <list type="bullet">
/// <item>server → charge point messages are injected straight into the local OCPP handler,</item>
/// <item>charge point → server messages are sent over the live WebSocket to the connected CSMS,</item>
/// <item>the rows are paced by the CreatedTime gaps, and every live response is shown side by side
/// with the stored Response (JSON-deep compared, not text compared).</item>
/// </list>
/// The response wait is infinite by default (0 = sonsuz) because the peer may be under a debugger and
/// answer very late; "Durdur" cancels the whole replay.
/// </summary>
public sealed class DatabaseTestTab : ChargePointTab
{
    private readonly DatabaseTestService _service = new();

    private readonly TextBox _connectionString = new() { Width = 620 };
    private readonly TextBox _table = new() { Text = "Websocket_log", Width = 140 };
    private readonly TextBox _transactionId = new() { Width = 130 };
    private readonly ComboBox _direction = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    private readonly NumericUpDown _timeoutSeconds = new() { Minimum = 0, Maximum = 86_400, Value = 0, Width = 75 };
    private readonly CheckBox _waitTiming = new() { Text = "Süreleri bekle", AutoSize = true, Checked = true };
    private readonly TextBox _idTagOverride = new() { Width = 130 };
    private readonly Label _infoLabel = new() { AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(3, 6, 3, 3) };

    private readonly DataGridView _grid = new();
    private readonly TextBox _transcript = new()
    {
        Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Both, WordWrap = false,
        Font = new Font("Consolas", 9f), BackColor = Color.FromArgb(250, 250, 250),
    };

    private readonly Button _testButton, _saveButton, _fetchButton, _replayButton, _stopButton;

    private List<WebsocketLogRow> _rows = new();
    private CancellationTokenSource? _cts;
    private int? _newTransactionId;

    private const int ColId = 0, ColTime = 1, ColType = 2, ColDir = 3,
                        ColMessage = 4, ColStored = 5, ColReceived = 6, ColSend = 7;

    public DatabaseTestTab()
    {
        _direction.Items.AddRange(DatabaseReplayHelpers.DirectionLabels.Cast<object>().ToArray());
        _direction.SelectedIndex = 0;

        _testButton = UiHelpers.MakeButton("Test Et", (_, _) => Run(TestConnectionAsync), 90);
        _saveButton = UiHelpers.MakeButton("Kaydet", (_, _) => SaveSettings(), 90);
        _fetchButton = UiHelpers.MakeButton("Getir", (_, _) => Run(OnFetchAsync), 90);
        _replayButton = UiHelpers.MakeButton("Yeniden Oynat", (_, _) => StartReplay(), 130);
        _stopButton = UiHelpers.MakeButton("Durdur", (_, _) => _cts?.Cancel(), 90);
        _stopButton.Enabled = false;
        var clearButton = UiHelpers.MakeButton("Temizle", (_, _) => _transcript.Clear(), 90);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 130));
        layout.Controls.Add(BuildConnectionBox(), 0, 0);
        layout.Controls.Add(BuildPlaybackBox(clearButton), 0, 1);
        layout.Controls.Add(BuildGridBox(), 0, 2);
        layout.Controls.Add(BuildTranscriptBox(), 0, 3);

        Controls.Add(layout);
    }

    protected override void OnBound()
    {
        var d = Cp.Settings.DatabaseTest;
        _connectionString.Text = d.ConnectionString;
        _table.Text = string.IsNullOrWhiteSpace(d.TableName) ? "Websocket_log" : d.TableName;
        _transactionId.Text = d.TransactionId;
        _timeoutSeconds.Value = Math.Clamp(d.TimeoutSeconds, 0, 86_400);
        _waitTiming.Checked = d.WaitTiming;
        _idTagOverride.Text = d.IdTag;
    }

    // ---------------------------------------------------------------- layout

    private Control BuildConnectionBox()
    {
        var box = new GroupBox { Text = "Veritabanı Bağlantısı (MySQL)", Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        var table = Stack();

        AddRow(table, Row(
            UiHelpers.MakeLabel("Connection String"), _connectionString,
            _testButton, _saveButton));
        AddRow(table, Row(
            UiHelpers.MakeLabel("Tablo"), _table,
            UiHelpers.MakeLabel("transactionId"), _transactionId, _fetchButton));

        box.Controls.Add(table);
        return box;
    }

    private Control BuildPlaybackBox(Button clearButton)
    {
        var box = new GroupBox { Text = "Oynatma", Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        var table = Stack();

        AddRow(table, Row(
            UiHelpers.MakeLabel("Yön"), _direction,
            UiHelpers.MakeLabel("IdTag (boş=orijinal)"), _idTagOverride,
            UiHelpers.MakeLabel("Zaman Aşımı (sn, 0=sonsuz)"), _timeoutSeconds,
            _waitTiming, _replayButton, _stopButton, clearButton));
        AddRow(table, Row(_infoLabel));

        box.Controls.Add(table);
        return box;
    }

    private Control BuildGridBox()
    {
        var box = new GroupBox { Text = "Kayıtlar (Message ↔ Response)", Dock = DockStyle.Fill };
        box.Controls.Add(_grid);

        _grid.Dock = DockStyle.Fill;
        _grid.ReadOnly = true;
        _grid.AllowUserToAddRows = false;
        _grid.RowHeadersVisible = false;
        _grid.AutoGenerateColumns = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders;
        _grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        _grid.Columns.Add(TextColumn("Id", 70));
        _grid.Columns.Add(TextColumn("CreatedTime", 140));
        _grid.Columns.Add(TextColumn("MessageType", 150));
        _grid.Columns.Add(TextColumn("Yön", 80));
        _grid.Columns.Add(TextColumn("Message", 320, fill: true));
        _grid.Columns.Add(TextColumn("Kayıtlı Cevap", 260, fill: true));
        _grid.Columns.Add(TextColumn("Alınan Cevap", 260, fill: true));
        _grid.Columns.Add(ButtonColumn("Gönder", 80));

        _grid.CellClick += Grid_CellClick;
        return box;
    }

    private Control BuildTranscriptBox()
    {
        var box = new GroupBox { Text = "Kayıt", Dock = DockStyle.Fill };
        box.Controls.Add(_transcript);
        return box;
    }

    private static DataGridViewTextBoxColumn TextColumn(string header, int width, bool fill = false) => new()
    {
        HeaderText = header,
        Width = width,
        MinimumWidth = 40,
        AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
        SortMode = DataGridViewColumnSortMode.NotSortable,
        ReadOnly = true,
    };

    private static DataGridViewButtonColumn ButtonColumn(string header, int width) => new()
    {
        HeaderText = header,
        Width = width,
        MinimumWidth = 60,
        Text = "Gönder",
        UseColumnTextForButtonValue = true,
        SortMode = DataGridViewColumnSortMode.NotSortable,
    };

    private async void Grid_CellClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex != ColSend || _cts is not null) return;
        var row = _grid.Rows[e.RowIndex];
        row.Cells[ColSend].Value = "…";
        await SendSingleRowAsync(e.RowIndex);
        row.Cells[ColSend].Value = "Gönder";
    }

    private static TableLayoutPanel Stack() => new()
    {
        Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 1, Padding = new Padding(6, 4, 6, 4),
    };

    private static void AddRow(TableLayoutPanel table, Control row)
    {
        int r = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(row, 0, r);
    }

    /// <summary>One horizontal row that sizes to its controls and never wraps.</summary>
    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0),
        };
        row.Controls.AddRange(controls);
        return row;
    }

    // ---------------------------------------------------------------- actions

    private void SaveSettings()
    {
        var d = Cp.Settings.DatabaseTest;
        d.ConnectionString = _connectionString.Text.Trim();
        d.TableName = string.IsNullOrWhiteSpace(_table.Text.Trim()) ? "Websocket_log" : _table.Text.Trim();
        d.TransactionId = _transactionId.Text.Trim();
        d.TimeoutSeconds = (int)_timeoutSeconds.Value;
        d.WaitTiming = _waitTiming.Checked;
        d.IdTag = _idTagOverride.Text.Trim();
        SettingsStore.Save(Cp.Settings);
        Report("■ Ayarlar kaydedildi (settings.json).");
    }

    private async Task TestConnectionAsync()
    {
        var connStr = _connectionString.Text.Trim();
        if (string.IsNullOrEmpty(connStr)) throw new InvalidOperationException("Connection String boş.");
        _testButton.Enabled = false;
        try
        {
            await _service.TestConnectionAsync(connStr);
            Report("✓ MySQL bağlantısı başarılı.");
        }
        finally { _testButton.Enabled = true; }
    }

    private async Task OnFetchAsync()
    {
        var connStr = _connectionString.Text.Trim();
        var table = _table.Text.Trim();
        var tid = _transactionId.Text.Trim();
        if (string.IsNullOrEmpty(connStr) || string.IsNullOrEmpty(table) || string.IsNullOrEmpty(tid))
            throw new InvalidOperationException("Connection String, tablo ve transactionId doldurulmalı.");

        SetBusy(true);
        try
        {
            SaveSettings();
            Report($"▶ '{tid}' aranıyor ({table})…");
            var (lookup, rows) = await _service.LoadAsync(connStr, table, tid);

            _rows = rows.ToList();
            PopulateGrid();
            _infoLabel.Text =
                $"Başlangıç Id: {lookup.StartId}   Bitiş Id: {lookup.EndId}   StationCode: {lookup.StationCode}   " +
                $"kayıt: {lookup.RangeRowCount} (transaction: {lookup.TransactionRowCount})";
            Report($"   Başlangıç Id: {lookup.StartId}, Bitiş Id: {lookup.EndId}, StationCode: {lookup.StationCode}, " +
                   $"{lookup.RangeRowCount} kayıt yüklendi (Id aralığında, StationCode eşleşen).");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void PopulateGrid()
    {
        _grid.Rows.Clear();
        foreach (var r in _rows)
        {
            var idx = _grid.Rows.Add(
                r.Id,
                r.CreatedTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                r.MessageType ?? "",
                DirectionLabel(DatabaseReplayHelpers.ResolveDirection(r, DatabaseReplayHelpers.Direction.Auto)),
                DatabaseReplayHelpers.Compact(r.Message),
                DatabaseReplayHelpers.Compact(r.Response),
                "");
            _grid.Rows[idx].Cells[ColSend].Value = "Gönder";
        }
    }

    private void StartReplay()
    {
        if (_rows.Count == 0)
        {
            MessageBox.Show("Önce 'Getir' ile kayıtları yükleyin.", "Veritabanı Testi", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (_cts is not null) return; // already running

        _cts = new CancellationTokenSource();
        SetBusy(true);
        _newTransactionId = null;
        Report("▶ Oynatma başladı. Cevap beklerken 'Durdur' ile iptal edebilirsiniz.");
        Run(async () => await RunReplayAsync(_cts.Token));
    }

    private async Task RunReplayAsync(CancellationToken ct)
    {
        try
        {
            var overrideDir = (DatabaseReplayHelpers.Direction)_direction.SelectedIndex;
            var timeout = _timeoutSeconds.Value == 0
                ? Timeout.InfiniteTimeSpan
                : TimeSpan.FromSeconds((double)_timeoutSeconds.Value);
            var waitTiming = _waitTiming.Checked;

            DateTime? previous = null;
            for (int i = 0; i < _rows.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var row = _rows[i];

                if (waitTiming && i > 0 && previous is DateTime p && row.CreatedTime is DateTime c && c > p)
                {
                    var gap = c - p;
                    Report($"   {gap.TotalMinutes:0.#} dk CreatedTime aralığı bekleniyor…");
                    await Task.Delay(gap, ct);
                }
                previous = row.CreatedTime;

                await ReplayRowAsync(i, row, overrideDir, timeout, ct);
            }
            Report("■ Oynatma tamamlandı.");
        }
        catch (OperationCanceledException)
        {
            Report("■ Durduruldu.");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            SetBusy(false);
        }
    }

    /// <summary>Sends a single row on demand (Gönder button click).</summary>
    private async Task SendSingleRowAsync(int index)
    {
        if (index < 0 || index >= _rows.Count) return;
        var row = _rows[index];
        var overrideDir = (DatabaseReplayHelpers.Direction)_direction.SelectedIndex;
        var timeout = _timeoutSeconds.Value == 0
            ? Timeout.InfiniteTimeSpan
            : TimeSpan.FromSeconds((double)_timeoutSeconds.Value);

        try
        {
            await ReplayRowAsync(index, row, overrideDir, timeout, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Report($"   #{row.Id} hata: {ex.Message}");
        }
    }

    private async Task ReplayRowAsync(int index, WebsocketLogRow row, DatabaseReplayHelpers.Direction overrideDir, TimeSpan timeout, CancellationToken ct)
    {
        var dir = DatabaseReplayHelpers.ResolveDirection(row, overrideDir);
        SetCell(index, ColDir, DirectionLabel(dir));

        if (!DatabaseReplayHelpers.TryParseCall(row.Message, row.MessageType, out var action, out var payload))
        {
            Report($"   #{row.Id} [{row.MessageType}] mesaj çözümlenemedi — atlandı.");
            return;
        }

        // --- payload manipülasyonları ---
        payload = ManipulatePayload(action, payload);

        ScrollTo(index);
        Report($"   #{row.Id} [{action}] gönderiliyor ({DirectionLabel(dir)})…");

        string? received = null;
        try
        {
            if (dir == DatabaseReplayHelpers.Direction.ServerToChargePoint)
            {
                // Sunucu → cihaz: simülatörün handler'ına doğrudan enjekte et (bağlantı gerekmez).
                received = await Cp.HandleIncomingRawAsync(action, payload);
            }
            else
            {
                // Cihaz → sunucu: gerçek WebSocket üzerinden bağlı CSMS'e gönder.
                if (!Cp.IsConnected)
                {
                    Report($"   #{row.Id} [{action}] atlandı — WebSocket bağlantısı yok.");
                    return;
                }
                received = await Cp.SendRawAsync(action, payload, timeout, ct);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TimeoutException)
        {
            Report($"   #{row.Id} [{action}] zaman aşımı: {timeout.TotalSeconds:0} sn içinde cevap gelmedi.");
            return;
        }
        catch (Exception ex)
        {
            Report($"   #{row.Id} [{action}] hata: {ex.Message}");
            return;
        }

        // --- Her CP→CS cevabından transactionId yakala (yanıt StartTransaction response olabilir) ---
        if (dir == DatabaseReplayHelpers.Direction.ChargePointToServer && received is not null)
            CaptureTransactionId(received);

        SetCell(index, ColReceived, DatabaseReplayHelpers.Compact(received));
        var (match, note) = DatabaseReplayHelpers.CompareResponses(row.Response, received);
        Report($"   #{row.Id} [{action}] → {(match ? "EŞLEŞTİ" : "FARKLI")} ({note})" +
               (string.IsNullOrWhiteSpace(received) ? "" : $" — {DatabaseReplayHelpers.Compact(received, 300)}"));
    }

    // ---------------------------------------------------------------- payload manipulation

    /// <summary>
    /// Replaces IdTag in StartTransaction and transactionId in subsequent messages.
    /// </summary>
    private string ManipulatePayload(string action, string payload)
    {
        try
        {
            var node = JsonNode.Parse(payload);
            if (node is null) return payload;
            bool changed = false;

            // StartTransaction: replace idTag (id_tag veya idTag)
            if (action.Equals(OcppAction.StartTransaction, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(_idTagOverride.Text))
            {
                var idTag = _idTagOverride.Text.Trim();
                if (node["id_tag"] is not null) { node["id_tag"] = idTag; changed = true; }
                else if (node["idTag"] is not null) { node["idTag"] = idTag; changed = true; }
                if (changed) Report($"   → idTag '{idTag}' olarak değiştirildi.");
            }

            // StopTransaction / MeterValues: replace transactionId
            if (_newTransactionId.HasValue &&
                (action.Equals(OcppAction.StopTransaction, StringComparison.OrdinalIgnoreCase) ||
                 action.Equals(OcppAction.MeterValues, StringComparison.OrdinalIgnoreCase)))
            {
                string[] keys = ["transaction_id", "transactionId", "TransactionId"];
                foreach (var key in keys)
                {
                    if (node[key] is not null)
                    {
                        var txnId = node[key]!.GetValue<int>();
                        node[key] = _newTransactionId.Value;
                        Report($"   → {key}: {txnId} → {_newTransactionId.Value} olarak değiştirildi.");
                        changed = true;
                        break;
                    }
                }
                if (!changed)
                    Report($"   ⚠ ManipulatePayload: '{action}' mesajında transactionId alanı bulunamadı");
            }

            return changed ? node.ToJsonString() : payload;
        }
        catch (Exception ex)
        {
            Report($"   ⚠ ManipulatePayload hata: {ex.Message}");
            return payload;
        }
    }

    /// <summary>Extracts transactionId from a StartTransaction response.
    /// Handles bare JSON, CALLRESULT [3, id, payload], and CALL [2, id, action, payload] frames.</summary>
    /// <summary>Extracts connector_id from the StartTransaction row in _rows.</summary>
    private int? ExtractConnectorIdFromRows()
    {
        var startRow = _rows.FirstOrDefault(r =>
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

    private void CaptureTransactionId(string? response)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            Report("   ⚠ CaptureTransactionId: boş cevap");
            return;
        }
        try
        {
            JsonNode? payload = null;
            var root = JsonNode.Parse(response);
            if (root is JsonArray arr && arr.Count >= 3)
            {
                if (arr[0] is JsonValue v0 && v0.TryGetValue<int>(out var t0) && t0 == 3)
                    payload = arr[2];
                else if (arr[0] is JsonValue v1 && v1.TryGetValue<int>(out var t1) && t1 == 2)
                    payload = arr[3];
            }
            else
                payload = root;

            if (payload is null)
            {
                Report($"   ⚠ CaptureTransactionId: payload null (tip: {root?.GetType().Name})");
                return;
            }

            // transactionId'yi birden fazla yoldan ara (snake_case + camelCase)
            int? txnId = null;
            if (payload is JsonObject obj)
            {
                string[] keys = ["transaction_id", "transactionId", "TransactionId"];
                foreach (var key in keys)
                {
                    if (obj.TryGetPropertyValue(key, out var val) && val != null)
                    {
                        txnId = val.GetValue<int>();
                        break;
                    }
                }
            }

            if (txnId is not null)
            {
                _newTransactionId = txnId;
                Report($"   ★ Yeni transactionId alındı: {txnId}");
                // Connector'ı da güncelle (Konnektörler tabındaki durumu değişsin)
                var connId = ExtractConnectorIdFromRows();
                if (connId is not null)
                {
                    Cp.UpdateConnectorTransaction(connId.Value, txnId.Value);
                    Report($"   ★ Connector {connId} transactionId güncellendi: {txnId}");
                }
            }
            else
            {
                Report($"   ⚠ CaptureTransactionId: transactionId bulunamadı — cevap: {response[..Math.Min(200, response.Length)]}");
            }
        }
        catch (Exception ex)
        {
            Report($"   ⚠ CaptureTransactionId hata: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- grid / transcript helpers

    private static string DirectionLabel(DatabaseReplayHelpers.Direction dir) => dir switch
    {
        DatabaseReplayHelpers.Direction.ServerToChargePoint => "CS→CP",
        DatabaseReplayHelpers.Direction.ChargePointToServer => "CP→CS",
        _ => "?",
    };

    private void SetCell(int row, int col, string text) => this.RunOnUi(() =>
    {
        if (row < _grid.Rows.Count) _grid.Rows[row].Cells[col].Value = text;
    });



    private void ScrollTo(int row) => this.RunOnUi(() =>
    {
        if (row < _grid.Rows.Count)
            _grid.FirstDisplayedScrollingRowIndex = Math.Max(0, row - 2);
    });

    private void SetBusy(bool busy)
    {
        _testButton.Enabled = !busy;
        _saveButton.Enabled = !busy;
        _fetchButton.Enabled = !busy;
        _replayButton.Enabled = !busy && _rows.Count > 0;
        _stopButton.Enabled = busy;
    }

    /// <summary>Appends one transcript line; safe to call from a background thread.</summary>
    private void Report(string message) => this.RunOnUi(() =>
    {
        var line = new StringBuilder()
            .Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append("  ").Append(message).AppendLine();
        _transcript.AppendText(line.ToString());
    });
}
