using System.Text;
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

    private const int ColId = 0, ColTime = 1, ColType = 2, ColDir = 3,
                        ColMessage = 4, ColStored = 5, ColReceived = 6, ColResult = 7;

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
        _grid.Columns.Add(TextColumn("Sonuç", 140));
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
            _grid.Rows.Add(
                r.Id,
                r.CreatedTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                r.MessageType ?? "",
                DirectionLabel(DatabaseReplayHelpers.ResolveDirection(r, DatabaseReplayHelpers.Direction.Auto)),
                DatabaseReplayHelpers.Compact(r.Message),
                DatabaseReplayHelpers.Compact(r.Response),
                "",
                "");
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

    private async Task ReplayRowAsync(int index, WebsocketLogRow row, DatabaseReplayHelpers.Direction overrideDir, TimeSpan timeout, CancellationToken ct)
    {
        var dir = DatabaseReplayHelpers.ResolveDirection(row, overrideDir);
        SetCell(index, ColDir, DirectionLabel(dir));

        if (!DatabaseReplayHelpers.TryParseCall(row.Message, row.MessageType, out var action, out var payload))
        {
            MarkResult(index, "mesaj yok / çözümlenemedi", Color.Gray);
            Report($"   #{row.Id} [{row.MessageType}] mesaj çözümlenemedi — atlandı.");
            return;
        }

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
                    MarkResult(index, "bağlantı yok (CP→CS)", Color.Gray);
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
            MarkResult(index, "zaman aşımı", Color.Firebrick);
            Report($"   #{row.Id} [{action}] zaman aşımı: {timeout.TotalSeconds:0} sn içinde cevap gelmedi.");
            return;
        }
        catch (Exception ex)
        {
            MarkResult(index, "hata: " + ex.Message, Color.Firebrick);
            Report($"   #{row.Id} [{action}] hata: {ex.Message}");
            return;
        }

        SetCell(index, ColReceived, DatabaseReplayHelpers.Compact(received));
        var (match, note) = DatabaseReplayHelpers.CompareResponses(row.Response, received);
        MarkResult(index, match ? "Eşleşti" : note == "kayıtlı cevap yok" ? "kayıtlı cevap yok" : "Farklı",
            match ? Color.SeaGreen : Color.Firebrick);
        Report($"   #{row.Id} [{action}] → {(match ? "EŞLEŞTİ" : "FARKLI")} ({note})" +
               (string.IsNullOrWhiteSpace(received) ? "" : $" — {DatabaseReplayHelpers.Compact(received, 300)}"));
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

    private void MarkResult(int row, string text, Color color) => this.RunOnUi(() =>
    {
        if (row >= _grid.Rows.Count) return;
        var cell = _grid.Rows[row].Cells[ColResult];
        cell.Value = text;
        cell.Style.BackColor = color;
        cell.Style.ForeColor = color == Color.SeaGreen || color == Color.Firebrick ? Color.White : Color.Black;
        cell.Style.SelectionBackColor = color;
        cell.Style.SelectionForeColor = Color.White;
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
