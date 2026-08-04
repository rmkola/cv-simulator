using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Ocpp.Core.Simulation;
using Ocpp.Core.Types;

namespace OcppSimulator.Mac.Tabs;

/// <summary>
/// One button per CP→CS message plus canned misbehavior scenarios. Every send bypasses the domain
/// state machine, so messages can be sent out of order, duplicated, stale or malformed on purpose to
/// reproduce what badly behaving field devices do to the Central System.
/// </summary>
public sealed class QuickCommandsTab : ChargePointTab
{
    private const int MaxTranscriptLines = 500;

    private readonly NumericUpDown _connectorId = new() { Minimum = 0, Maximum = 100, Value = 1, Width = 90 };
    private readonly TextBox _idTag = new() { Text = "RFID-001", Width = 120 };
    private readonly NumericUpDown _transactionId = new() { Minimum = 0, Maximum = 999_999_999, Value = 1, Width = 120 };
    private readonly NumericUpDown _meterWh = new() { Minimum = 0, Maximum = 999_999_999, Value = 0, Increment = 100, Width = 120 };
    private readonly NumericUpDown _powerW = new() { Minimum = 0, Maximum = 350_000, Value = 11_000, Increment = 1000, Width = 120 };
    private readonly NumericUpDown _soc = new() { Minimum = 0, Maximum = 100, Value = 50, Width = 100 };

    private readonly ComboBox _status = UiHelpers.EnumCombo(ChargePointStatus.Available);
    private readonly ComboBox _errorCode = UiHelpers.EnumCombo(ChargePointErrorCode.NoError);
    private readonly ComboBox _stopReason = UiHelpers.EnumCombo(Reason.Local);
    private readonly ComboBox _meterContext = UiHelpers.EnumCombo(ReadingContext.SamplePeriodic);
    private readonly ComboBox _diagnosticsStatus = UiHelpers.EnumCombo(DiagnosticsStatus.Idle);
    private readonly ComboBox _firmwareStatus = UiHelpers.EnumCombo(FirmwareStatus.Idle);

    private readonly TextBox _vendorId = new() { Text = "CW", Width = 90 };
    private readonly TextBox _messageId = new() { Text = "ping", Width = 90 };
    private readonly TextBox _data = new() { Text = "hello", Width = 120 };

    private readonly NumericUpDown _timeOffset = new() { Minimum = -86_400, Maximum = 86_400, Value = 0, Width = 110 };
    private readonly NumericUpDown _repeatCount = new() { Minimum = 1, Maximum = 1000, Value = 1, Width = 100 };
    private readonly NumericUpDown _repeatInterval = new() { Minimum = 0, Maximum = 60_000, Value = 250, Increment = 50, Width = 110 };
    private readonly ComboBox _distortion = new() { Width = 190 };
    private readonly TextBox _distortionField = new() { Width = 120, PlaceholderText = "alan adı" };

    private readonly ComboBox _scenario = new() { Width = 330 };
    private readonly TextBlock _scenarioInfo = new() { Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };

    private readonly TextBox _unknownAction = new() { Text = "UnknownAction", Width = 170 };
    private readonly TextBox _unknownPayload = new() { Text = "{\"foo\":\"bar\"}", Width = 230 };

    private readonly TextBox _transcript = new()
    {
        AcceptsReturn = true, IsReadOnly = true, TextWrapping = TextWrapping.NoWrap,
        FontFamily = new FontFamily("Consolas, Menlo, monospace"), FontSize = 12,
        Background = new SolidColorBrush(Color.FromRgb(245, 245, 245)),
    };

    private readonly List<Button> _sendButtons = new();
    private readonly List<string> _lines = new();
    private Button _stop = null!;
    private CancellationTokenSource? _cts;

    protected override Control Build()
    {
        foreach (var (_, label) in DistortionLabels.All) _distortion.Items.Add(label);
        _distortion.SelectedIndex = 0;

        foreach (var s in QuickScenarioCatalog.All) _scenario.Items.Add(s.Title);
        _scenario.SelectionChanged += (_, _) => ShowScenarioInfo();
        _scenario.SelectedIndex = 0;

        _stop = UiHelpers.Button("Durdur", () => _cts?.Cancel(), 90);
        _stop.IsEnabled = false;

        var top = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 430,
            Content = new StackPanel
            {
                Spacing = 6,
                Margin = new Thickness(10, 8, 10, 4),
                Children = { BuildParameters(), BuildCommands(), BuildScenarios() },
            },
        };

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(top, 0);
        var transcript = BuildTranscript();
        Grid.SetRow(transcript, 1);
        grid.Children.Add(top);
        grid.Children.Add(transcript);

        ShowScenarioInfo();
        return grid;
    }

    // ---------------------------------------------------------------- layout

    private Control BuildParameters()
    {
        var panel = new StackPanel { Spacing = 4 };

        panel.Children.Add(Line(
            UiHelpers.Label("Konnektör"), _connectorId,
            UiHelpers.Label("idTag"), _idTag,
            UiHelpers.Label("transactionId"), _transactionId,
            UiHelpers.Label("Sayaç (Wh)"), _meterWh));
        panel.Children.Add(Line(
            UiHelpers.Label("Güç (W)"), _powerW,
            UiHelpers.Label("SoC %"), _soc,
            UiHelpers.Button("Mevcut Durumdan Doldur", FillFromState, 190)));
        panel.Children.Add(Line(
            UiHelpers.Label("Durum"), _status,
            UiHelpers.Label("Hata Kodu"), _errorCode,
            UiHelpers.Label("Stop Reason"), _stopReason));
        panel.Children.Add(Line(
            UiHelpers.Label("Ölçüm Context"), _meterContext,
            UiHelpers.Label("Diagnostics"), _diagnosticsStatus,
            UiHelpers.Label("Firmware"), _firmwareStatus));
        panel.Children.Add(Line(
            UiHelpers.Label("vendorId"), _vendorId,
            UiHelpers.Label("messageId"), _messageId,
            UiHelpers.Label("data"), _data));
        panel.Children.Add(Line(
            UiHelpers.Label("Zaman kayması (sn)"), _timeOffset,
            UiHelpers.Label("Tekrar"), _repeatCount,
            UiHelpers.Label("Aralık (ms)"), _repeatInterval));
        panel.Children.Add(Line(
            UiHelpers.Label("Bozukluk"), _distortion, _distortionField, _stop));

        return Group("Parametreler", panel);
    }

    private Control BuildCommands()
    {
        var panel = new StackPanel { Spacing = 4 };
        foreach (var group in QuickCommandCatalog.Groups)
        {
            var row = new WrapPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(UiHelpers.Label(group + ":"));
            foreach (var command in QuickCommandCatalog.All.Where(c => c.Group == group))
            {
                var button = UiHelpers.Button(command.Title, () => SendCommand(command), 230);
                _sendButtons.Add(button);
                row.Children.Add(button);
            }
            panel.Children.Add(row);
        }
        return Group("Komutlar (CP → CS)", panel);
    }

    private Control BuildScenarios()
    {
        var runScenario = UiHelpers.Button("Senaryoyu Çalıştır", RunScenario, 170);
        var sendUnknown = UiHelpers.Button("Serbest Aksiyon Gönder", SendUnknownAction, 190);
        _sendButtons.Add(runScenario);
        _sendButtons.Add(sendUnknown);

        var panel = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                Line(_scenario, runScenario),
                _scenarioInfo,
                Line(UiHelpers.Label("Aksiyon"), _unknownAction, UiHelpers.Label("Payload"), _unknownPayload, sendUnknown),
            },
        };
        return Group("Dengesiz Cihaz Senaryoları", panel);
    }

    private Control BuildTranscript()
    {
        var clear = UiHelpers.Button("Temizle", ClearTranscript, 90);
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Gönderim Kaydı", FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center },
                clear,
            },
        };

        var dock = new DockPanel { Margin = new Thickness(10, 0, 10, 8) };
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        dock.Children.Add(_transcript);
        return dock;
    }

    private static Control Group(string header, Control content)
    {
        var dock = new DockPanel();
        var title = new TextBlock { Text = header, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 4, 0, 4) };
        DockPanel.SetDock(title, Dock.Top);
        dock.Children.Add(title);
        dock.Children.Add(content);
        return new Border
        {
            BorderBrush = Brushes.LightGray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 4, 8, 8),
            Child = dock,
        };
    }

    private static StackPanel Line(params Control[] controls)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 2, 0, 2) };
        foreach (var c in controls) { c.VerticalAlignment = VerticalAlignment.Center; p.Children.Add(c); }
        return p;
    }

    // ---------------------------------------------------------------- actions

    /// <summary>Snapshots the editors into the parameter object every send reads from.</summary>
    private QuickCommandParameters ReadParameters() => new()
    {
        ConnectorId = (int)(_connectorId.Value ?? 1),
        IdTag = _idTag.Text ?? "",
        TransactionId = (int)(_transactionId.Value ?? 0),
        MeterWh = (int)(_meterWh.Value ?? 0),
        PowerW = (double)(_powerW.Value ?? 0),
        SoCPercent = (double)(_soc.Value ?? 0),
        Status = _status.SelectedEnum<ChargePointStatus>(),
        ErrorCode = _errorCode.SelectedEnum<ChargePointErrorCode>(),
        StopReason = _stopReason.SelectedEnum<Reason>(),
        MeterContext = _meterContext.SelectedEnum<ReadingContext>(),
        DiagnosticsStatus = _diagnosticsStatus.SelectedEnum<DiagnosticsStatus>(),
        FirmwareStatus = _firmwareStatus.SelectedEnum<FirmwareStatus>(),
        VendorId = _vendorId.Text ?? "",
        MessageId = _messageId.Text ?? "",
        Data = _data.Text ?? "",
        TimestampOffsetSeconds = (int)(_timeOffset.Value ?? 0),
        RepeatCount = (int)(_repeatCount.Value ?? 1),
        RepeatIntervalMs = (int)(_repeatInterval.Value ?? 0),
        Distortion = DistortionLabels.All[Math.Max(0, _distortion.SelectedIndex)].Kind,
        DistortionField = _distortionField.Text,
    };

    private void FillFromState()
    {
        var c = Cp.GetConnector((int)(_connectorId.Value ?? 1));
        if (c is null) return;
        _meterWh.Value = Math.Clamp((decimal)Math.Round(c.MeterWh), 0, 999_999_999);
        _powerW.Value = Math.Clamp((decimal)c.ChargingPowerW, 0, 350_000);
        _soc.Value = Math.Clamp((decimal)Math.Round(c.StateOfChargePercent), 0, 100);
        _transactionId.Value = Math.Clamp((decimal)(c.ActiveTransaction?.TransactionId ?? 0), 0, 999_999_999);
        _status.SelectedItem = c.Status.ToString();
        _errorCode.SelectedItem = c.ErrorCode.ToString();
        if (c.ActiveTransaction is { } tx) _idTag.Text = tx.IdTag;
    }

    private void SendCommand(QuickCommand command)
    {
        var p = ReadParameters();
        Execute(ct => QuickCommandRunner.RunAsync(Cp, command, p, Report, ct: ct));
    }

    private void RunScenario()
    {
        if (_scenario.SelectedIndex < 0) return;
        var scenario = QuickScenarioCatalog.All[_scenario.SelectedIndex];
        var p = ReadParameters();
        Execute(ct => QuickCommandRunner.RunScenarioAsync(Cp, scenario, p, Report, ct: ct));
    }

    private void SendUnknownAction()
    {
        var action = (_unknownAction.Text ?? "").Trim();
        if (string.IsNullOrEmpty(action)) return;
        var payload = string.IsNullOrWhiteSpace(_unknownPayload.Text) ? "{}" : _unknownPayload.Text!;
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
        foreach (var b in _sendButtons) b.IsEnabled = !busy && Cp.IsConnected;
        _stop.IsEnabled = busy;
    }

    private void ShowScenarioInfo() =>
        _scenarioInfo.Text = _scenario.SelectedIndex >= 0
            ? QuickScenarioCatalog.All[_scenario.SelectedIndex].Description
            : "";

    private void ClearTranscript()
    {
        _lines.Clear();
        _transcript.Text = "";
    }

    /// <summary>Appends one transcript line; safe to call from the send loop's thread.</summary>
    private void Report(string message) => UiHelpers.RunOnUi(() =>
    {
        _lines.Add($"{DateTime.Now:HH:mm:ss.fff}  {message}");
        if (_lines.Count > MaxTranscriptLines) _lines.RemoveRange(0, _lines.Count - MaxTranscriptLines);
        _transcript.Text = string.Join("\n", _lines);
        _transcript.CaretIndex = _transcript.Text.Length; // keep the newest line in view
    });

    public override void RefreshUi()
    {
        var busy = _cts is not null;
        foreach (var b in _sendButtons) b.IsEnabled = !busy && Cp.IsConnected;
        _stop.IsEnabled = busy;
    }
}
