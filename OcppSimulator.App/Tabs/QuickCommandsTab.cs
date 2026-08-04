using System.Text;
using Ocpp.Core.Simulation;
using Ocpp.Core.Types;

namespace OcppSimulator.App.Tabs;

/// <summary>
/// One button per CP→CS message plus canned misbehavior scenarios. Every send bypasses the domain
/// state machine, so messages can be sent out of order, duplicated, stale or malformed on purpose to
/// reproduce what badly behaving field devices do to the Central System.
/// </summary>
public sealed class QuickCommandsTab : ChargePointTab
{
    private readonly NumericUpDown _connectorId = new() { Minimum = 0, Maximum = 100, Value = 1, Width = 55 };
    private readonly TextBox _idTag = new() { Text = "RFID-001", Width = 110 };
    private readonly NumericUpDown _transactionId = new() { Minimum = 0, Maximum = 999_999_999, Value = 1, Width = 90 };
    private readonly NumericUpDown _meterWh = new() { Minimum = 0, Maximum = 999_999_999, Value = 0, Increment = 100, Width = 90 };
    private readonly NumericUpDown _meterIncrement = new() { Minimum = 0, Maximum = 1_000_000, Value = 1000, Increment = 100, Width = 90 };
    private readonly NumericUpDown _powerW = new() { Minimum = 0, Maximum = 350_000, Value = 11_000, Increment = 1000, Width = 80 };
    private readonly NumericUpDown _soc = new() { Minimum = 0, Maximum = 100, Value = 0, Width = 55 };

    private readonly ComboBox _status = UiHelpers.MakeEnumCombo(ChargePointStatus.Available);
    private readonly ComboBox _errorCode = UiHelpers.MakeEnumCombo(ChargePointErrorCode.NoError);
    private readonly ComboBox _stopReason = UiHelpers.MakeEnumCombo(Reason.Local);
    private readonly ComboBox _meterContext = UiHelpers.MakeEnumCombo(ReadingContext.SamplePeriodic);
    private readonly ComboBox _diagnosticsStatus = UiHelpers.MakeEnumCombo(DiagnosticsStatus.Idle);
    private readonly ComboBox _firmwareStatus = UiHelpers.MakeEnumCombo(FirmwareStatus.Idle);

    private readonly TextBox _vendorId = new() { Text = "CW", Width = 80 };
    private readonly TextBox _messageId = new() { Text = "ping", Width = 80 };
    private readonly TextBox _data = new() { Text = "hello", Width = 110 };

    private readonly NumericUpDown _timeOffset = new() { Minimum = -86_400, Maximum = 86_400, Value = 0, Width = 80 };
    private readonly NumericUpDown _repeatCount = new() { Minimum = 1, Maximum = 1000, Value = 1, Width = 60 };
    private readonly NumericUpDown _repeatInterval = new() { Minimum = 0, Maximum = 60_000, Value = 250, Increment = 50, Width = 70 };
    private readonly ComboBox _distortion = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    private readonly TextBox _distortionField = new() { Width = 110, PlaceholderText = "alan adı" };

    private readonly ComboBox _scenario = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
    private readonly Label _scenarioInfo = new() { AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(3, 8, 3, 3) };

    private readonly TextBox _unknownAction = new() { Text = "UnknownAction", Width = 160 };
    private readonly TextBox _unknownPayload = new() { Text = "{\"foo\":\"bar\"}", Width = 220 };

    private readonly TextBox _transcript = new()
    {
        Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Both, WordWrap = false,
        Font = new Font("Consolas", 9f), BackColor = Color.FromArgb(245, 245, 245),
    };

    private readonly List<Button> _sendButtons = new();
    private readonly Button _stop;
    private CancellationTokenSource? _cts;

    public QuickCommandsTab()
    {
        foreach (var (_, label) in DistortionLabels.All) _distortion.Items.Add(label);
        _distortion.SelectedIndex = 0;

        foreach (var s in QuickScenarioCatalog.All) _scenario.Items.Add(s.Title);
        _scenario.SelectedIndexChanged += (_, _) => ShowScenarioInfo();
        _scenario.SelectedIndex = 0;

        _stop = UiHelpers.MakeButton("Durdur", (_, _) => _cts?.Cancel(), 90);
        _stop.Enabled = false;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(BuildParameters(), 0, 0);
        layout.Controls.Add(BuildCommands(), 0, 1);
        layout.Controls.Add(BuildScenarios(), 0, 2);
        layout.Controls.Add(BuildTranscript(), 0, 3);

        Controls.Add(layout);
        ShowScenarioInfo();
    }

    // ---------------------------------------------------------------- layout

    private Control BuildParameters()
    {
        var box = new GroupBox { Text = "Parametreler", Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        var table = Stack();

        AddRow(table, Row(
            UiHelpers.MakeLabel("Konnektör"), _connectorId,
            UiHelpers.MakeLabel("idTag"), _idTag,
            UiHelpers.MakeLabel("transactionId"), _transactionId,
            UiHelpers.MakeLabel("Sayaç (Wh)"), _meterWh,
            UiHelpers.MakeLabel("Artış (Wh)"), _meterIncrement));

        AddRow(table, Row(
            UiHelpers.MakeLabel("Güç (W)"), _powerW,
            UiHelpers.MakeLabel("SoC % (0=gönderme)"), _soc,
            UiHelpers.MakeLabel("Durum"), _status,
            UiHelpers.MakeLabel("Hata Kodu"), _errorCode));

        AddRow(table, Row(
            UiHelpers.MakeLabel("Stop Reason"), _stopReason,
            UiHelpers.MakeLabel("Ölçüm Context"), _meterContext,
            UiHelpers.MakeLabel("Diagnostics"), _diagnosticsStatus));

        AddRow(table, Row(
            UiHelpers.MakeLabel("Firmware"), _firmwareStatus,
            UiHelpers.MakeLabel("vendorId"), _vendorId,
            UiHelpers.MakeLabel("messageId"), _messageId,
            UiHelpers.MakeLabel("data"), _data));

        AddRow(table, Row(
            UiHelpers.MakeLabel("Zaman kayması (sn)"), _timeOffset,
            UiHelpers.MakeLabel("Tekrar"), _repeatCount,
            UiHelpers.MakeLabel("Aralık (ms)"), _repeatInterval,
            UiHelpers.MakeLabel("Bozukluk"), _distortion, _distortionField,
            _stop));

        AddRow(table, Row(
            UiHelpers.MakeButton("Yeni Oturum", (_, _) => ResetSession(), 130),
            UiHelpers.MakeButton("Mevcut Durumdan Doldur", (_, _) => FillFromState(), 170)));

        box.Controls.Add(table);
        return box;
    }

    private Control BuildCommands()
    {
        var box = new GroupBox { Text = "Komutlar (CP → CS)", Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        var table = Stack();

        foreach (var group in QuickCommandCatalog.Groups)
        {
            var row = Row(UiHelpers.MakeLabel(group + ":"));
            foreach (var command in QuickCommandCatalog.All.Where(c => c.Group == group))
            {
                var button = UiHelpers.MakeButton(command.Title, (_, _) => SendCommand(command), 190);
                _sendButtons.Add(button);
                row.Controls.Add(button);
            }
            AddRow(table, row);
        }

        box.Controls.Add(table);
        return box;
    }

    private Control BuildScenarios()
    {
        var box = new GroupBox { Text = "Dengesiz Cihaz Senaryoları", Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        var table = Stack();

        var runScenario = UiHelpers.MakeButton("Senaryoyu Çalıştır", (_, _) => RunScenario(), 150);
        _sendButtons.Add(runScenario);
        AddRow(table, Row(_scenario, runScenario));
        AddRow(table, Row(_scenarioInfo));

        var sendUnknown = UiHelpers.MakeButton("Serbest Aksiyon Gönder", (_, _) => SendUnknownAction(), 170);
        _sendButtons.Add(sendUnknown);
        AddRow(table, Row(
            UiHelpers.MakeLabel("Aksiyon"), _unknownAction,
            UiHelpers.MakeLabel("Payload"), _unknownPayload, sendUnknown));

        box.Controls.Add(table);
        return box;
    }

    private Control BuildTranscript()
    {
        var box = new GroupBox { Text = "Gönderim Kaydı", Dock = DockStyle.Fill };
        var clear = UiHelpers.MakeButton("Temizle", (_, _) => _transcript.Clear(), 90);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(3) };
        bar.Controls.Add(clear);
        box.Controls.Add(_transcript);
        box.Controls.Add(bar);
        return box;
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

    /// <summary>One horizontal row that sizes to its controls. Never wraps: a wrapping row makes the
    /// AutoSize parents mis-measure their height and clip the last rows.</summary>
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

    /// <summary>Snapshots the editors into the parameter object every send reads from.</summary>
    private QuickCommandParameters ReadParameters() => new()
    {
        ConnectorId = (int)_connectorId.Value,
        IdTag = _idTag.Text,
        TransactionId = (int)_transactionId.Value,
        MeterWh = (int)_meterWh.Value,
        MeterIncrementWh = (int)_meterIncrement.Value,
        AdvanceMeterOnMeterValues = true,
        PowerW = (double)_powerW.Value,
        SoCPercent = (double)_soc.Value,
        Status = _status.SelectedEnum<ChargePointStatus>(),
        ErrorCode = _errorCode.SelectedEnum<ChargePointErrorCode>(),
        StopReason = _stopReason.SelectedEnum<Reason>(),
        MeterContext = _meterContext.SelectedEnum<ReadingContext>(),
        DiagnosticsStatus = _diagnosticsStatus.SelectedEnum<DiagnosticsStatus>(),
        FirmwareStatus = _firmwareStatus.SelectedEnum<FirmwareStatus>(),
        VendorId = _vendorId.Text,
        MessageId = _messageId.Text,
        Data = _data.Text,
        TimestampOffsetSeconds = (int)_timeOffset.Value,
        RepeatCount = (int)_repeatCount.Value,
        RepeatIntervalMs = (int)_repeatInterval.Value,
        Distortion = DistortionLabels.All[Math.Max(0, _distortion.SelectedIndex)].Kind,
        DistortionField = _distortionField.Text,
    };

    private void FillFromState()
    {
        var c = Cp.GetConnector((int)_connectorId.Value);
        if (c is null) return;
        _meterWh.Value = Math.Clamp((int)Math.Round(c.MeterWh), _meterWh.Minimum, _meterWh.Maximum);
        _powerW.Value = Math.Clamp((decimal)c.ChargingPowerW, _powerW.Minimum, _powerW.Maximum);
        _soc.Value = Math.Clamp((int)Math.Round(c.StateOfChargePercent), _soc.Minimum, _soc.Maximum);
        _transactionId.Value = Math.Clamp(c.ActiveTransaction?.TransactionId ?? 0, _transactionId.Minimum, _transactionId.Maximum);
        _status.SelectedItem = c.Status.ToString();
        _errorCode.SelectedItem = c.ErrorCode.ToString();
        if (c.ActiveTransaction is { } tx) _idTag.Text = tx.IdTag;
    }

    private void SendCommand(QuickCommand command)
    {
        var p = ReadParameters();
        Execute(ct => QuickCommandRunner.RunAsync(Cp, command, p, Report, ApplySession, ct));
    }

    private void RunScenario()
    {
        if (_scenario.SelectedIndex < 0) return;
        var scenario = QuickScenarioCatalog.All[_scenario.SelectedIndex];
        var p = ReadParameters();
        Execute(ct => QuickCommandRunner.RunScenarioAsync(Cp, scenario, p, Report, ApplySession, ct));
    }

    /// <summary>Pulls session results (advanced meter, transaction id from StartTransaction.conf) into the editors.</summary>
    private void ApplySession(QuickCommandParameters p) => this.RunOnUi(() =>
    {
        _meterWh.Value = Math.Clamp(p.MeterWh, _meterWh.Minimum, _meterWh.Maximum);
        _transactionId.Value = Math.Clamp(p.TransactionId, _transactionId.Minimum, _transactionId.Maximum);
    });

    /// <summary>Starts a fresh session: no transaction, meter back to zero, connector idle again.</summary>
    private void ResetSession()
    {
        _transactionId.Value = 0;
        _meterWh.Value = 0;
        _soc.Value = 0;
        _status.SelectedItem = nameof(ChargePointStatus.Available);
        _errorCode.SelectedItem = nameof(ChargePointErrorCode.NoError);
        Report("■ Yeni oturum: transactionId ve sayaç sıfırlandı.");
    }

    private void SendUnknownAction()
    {
        var action = _unknownAction.Text.Trim();
        if (string.IsNullOrEmpty(action)) return;
        var payload = string.IsNullOrWhiteSpace(_unknownPayload.Text) ? "{}" : _unknownPayload.Text;
        Execute(ct => QuickCommandRunner.SendUnknownActionAsync(Cp, action, payload, Report, ct));
    }

    /// <summary>Runs one send batch, keeping the buttons disabled (and "Durdur" enabled) until it finishes.</summary>
    private void Execute(Func<CancellationToken, Task> work)
    {
        if (_cts is not null) return; // a batch is already running
        _cts = new CancellationTokenSource();
        SetBusy(true);
        Run(async () =>
        {
            try { await work(_cts.Token); }
            catch (OperationCanceledException) { Report("■ Durduruldu."); }
            finally
            {
                _cts.Dispose();
                _cts = null;
                SetBusy(false);
            }
        });
    }

    private void SetBusy(bool busy)
    {
        foreach (var b in _sendButtons) b.Enabled = !busy && Cp.IsConnected;
        _stop.Enabled = busy;
    }

    private void ShowScenarioInfo() =>
        _scenarioInfo.Text = _scenario.SelectedIndex >= 0
            ? QuickScenarioCatalog.All[_scenario.SelectedIndex].Description
            : "";

    /// <summary>Appends one transcript line; safe to call from the send loop's thread.</summary>
    private void Report(string message) => this.RunOnUi(() =>
    {
        // A multiline TextBox only breaks lines on CRLF, and payload JSON may carry bare LFs.
        var text = message.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        var line = new StringBuilder()
            .Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append("  ").Append(text).AppendLine();
        _transcript.AppendText(line.ToString());
    });

    public override void RefreshUi()
    {
        var busy = _cts is not null;
        foreach (var b in _sendButtons) b.Enabled = !busy && Cp.IsConnected;
        _stop.Enabled = busy;
    }
}
