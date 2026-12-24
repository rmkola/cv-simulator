using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Ocpp.Core.Domain;
using Ocpp.Core.Messages;
using Ocpp.Core.Protocol;
using Ocpp.Core.Simulation;
using Ocpp.Core.Types;
using Xunit;

namespace Ocpp.Core.Tests;

/// <summary>
/// End-to-end tests: a real in-process CSMS (HttpListener + WebSocket, ocpp1.6) driving a full
/// ChargePoint through boot, transactions and a CS-initiated command.
/// </summary>
public sealed class IntegrationTests : IAsyncLifetime
{
    private readonly int _port = 9331;
    private TestCsms _csms = null!;

    public Task InitializeAsync()
    {
        _csms = new TestCsms(_port);
        _csms.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _csms.DisposeAsync();

    private ChargePoint NewChargePoint() => new(new ChargePointSettings
    {
        CentralSystemUrl = $"ws://localhost:{_port}/",
        ChargePointId = "TESTCP",
        NumberOfConnectors = 2,
        AutoBootOnConnect = true,
        AutoMeterValues = false,
    });

    private static async Task<bool> WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }

    [Fact]
    public async Task Connect_AutoBoot_IsAccepted()
    {
        await using var cp = NewChargePoint();
        await cp.ConnectAsync();

        Assert.True(await WaitFor(() => cp.LastBootStatus == RegistrationStatus.Accepted));
        Assert.True(cp.IsConnected);
    }

    [Fact]
    public async Task StartAndStopTransaction_UpdatesConnectorState()
    {
        await using var cp = NewChargePoint();
        await cp.ConnectAsync();
        Assert.True(await WaitFor(() => cp.LastBootStatus == RegistrationStatus.Accepted));

        var resp = await cp.StartTransactionAsync(1, "TAG-1");
        Assert.Equal(AuthorizationStatus.Accepted, resp.IdTagInfo.Status);
        Assert.True(resp.TransactionId > 0);
        Assert.Equal(ChargePointStatus.Charging, cp.GetConnector(1)!.Status);

        // Stopping leaves the connector in Finishing with the cable still plugged.
        await cp.StopTransactionAsync(1, Reason.Local);
        Assert.True(await WaitFor(() => cp.GetConnector(1)!.Status == ChargePointStatus.Finishing));
        Assert.Null(cp.GetConnector(1)!.ActiveTransaction);
        Assert.True(cp.GetConnector(1)!.CablePluggedIn);

        // Only unplugging frees the connector back to Available.
        await cp.UnplugAsync(1);
        Assert.True(await WaitFor(() => cp.GetConnector(1)!.Status == ChargePointStatus.Available));
        Assert.False(cp.GetConnector(1)!.CablePluggedIn);
    }

    [Fact]
    public async Task StartTransaction_Timestamp_IsUtc_NotLocalOffset()
    {
        await using var cp = NewChargePoint();

        // Capture the raw outgoing StartTransaction frame.
        string? startRaw = null;
        cp.Log += e =>
        {
            if (e is { Direction: LogDirection.Outgoing, Action: OcppAction.StartTransaction })
                startRaw = e.Raw;
        };

        await cp.ConnectAsync();
        Assert.True(await WaitFor(() => cp.LastBootStatus == RegistrationStatus.Accepted));

        var beforeUtc = DateTimeOffset.UtcNow;
        await cp.StartTransactionAsync(1, "TAG-1");
        var afterUtc = DateTimeOffset.UtcNow;

        Assert.NotNull(startRaw);
        var payload = OcppJson.ParseFrame(startRaw!).Payload!;
        var sent = payload["timestamp"]!.GetValue<DateTimeOffset>();

        // The sent instant must equal current UTC (±1 min), i.e. NOT shifted by a local offset (e.g. +3h).
        Assert.InRange(sent.ToUniversalTime(),
            beforeUtc.AddMinutes(-1), afterUtc.AddMinutes(1));
        Assert.Equal(TimeSpan.Zero, sent.Offset); // serialized as UTC (+00:00)
    }

    [Fact]
    public async Task StopTransaction_StaysFinishing_UntilUnplugged()
    {
        await using var cp = NewChargePoint();
        await cp.ConnectAsync();
        Assert.True(await WaitFor(() => cp.LastBootStatus == RegistrationStatus.Accepted));

        await cp.StartTransactionAsync(1, "TAG-1");
        await cp.StopTransactionAsync(1, Reason.Local);
        Assert.Equal(ChargePointStatus.Finishing, cp.GetConnector(1)!.Status);
        Assert.True(cp.GetConnector(1)!.CablePluggedIn);

        // Wait well past any scheduled follow-up (7s): it must STAY Finishing — nothing auto-unplugs.
        await Task.Delay(7000);
        Assert.Equal(ChargePointStatus.Finishing, cp.GetConnector(1)!.Status);
        Assert.True(cp.GetConnector(1)!.CablePluggedIn);
    }

    [Fact]
    public async Task RemoteStartTransaction_FromCsms_StartsCharging()
    {
        await using var cp = NewChargePoint();
        await cp.ConnectAsync();
        Assert.True(await WaitFor(() => cp.LastBootStatus == RegistrationStatus.Accepted));

        var frame = await _csms.CallChargePointAsync("TESTCP", OcppAction.RemoteStartTransaction,
            new RemoteStartTransactionRequest { ConnectorId = 1, IdTag = "REMOTE-TAG" });
        var result = frame.DeserializePayload<RemoteStartTransactionResponse>()!;

        Assert.Equal(RemoteStartStopStatus.Accepted, result.Status);
        Assert.True(await WaitFor(() => cp.GetConnector(1)!.Status == ChargePointStatus.Charging));
    }

    [Fact]
    public async Task GetConfiguration_FromCsms_ReturnsAllKeys()
    {
        await using var cp = NewChargePoint();
        await cp.ConnectAsync();
        Assert.True(await WaitFor(() => cp.LastBootStatus == RegistrationStatus.Accepted));

        var frame = await _csms.CallChargePointAsync("TESTCP", OcppAction.GetConfiguration, new GetConfigurationRequest());
        var result = frame.DeserializePayload<GetConfigurationResponse>()!;

        Assert.NotNull(result.ConfigurationKey);
        Assert.Equal(43, result.ConfigurationKey!.Count);
        Assert.Contains(result.ConfigurationKey, k => k.Key == "HeartbeatInterval");
    }

    [Fact]
    public async Task Reset_FromCsms_IsAcceptedAndReboots()
    {
        await using var cp = NewChargePoint();
        await cp.ConnectAsync();
        Assert.True(await WaitFor(() => cp.LastBootStatus == RegistrationStatus.Accepted));

        var bootCountBefore = _csms.BootCount;
        var frame = await _csms.CallChargePointAsync("TESTCP", OcppAction.Reset, new ResetRequest { Type = ResetType.Soft });
        var result = frame.DeserializePayload<ResetResponse>()!;

        Assert.Equal(ResetStatus.Accepted, result.Status);
        Assert.True(await WaitFor(() => _csms.BootCount > bootCountBefore)); // rebooted -> new BootNotification
    }

    [Fact]
    public async Task QuickCommand_StopTransaction_ForUnknownTransaction_GoesOnTheWire()
    {
        await using var cp = NewChargePoint();

        string? raw = null;
        cp.Log += e =>
        {
            if (e is { Direction: LogDirection.Outgoing, Action: OcppAction.StopTransaction }) raw = e.Raw;
        };

        await cp.ConnectAsync();
        Assert.True(await WaitFor(() => cp.LastBootStatus == RegistrationStatus.Accepted));

        // No transaction was ever started: the quick command must still send it (no state machine).
        var lines = new List<string>();
        await QuickCommandRunner.RunAsync(
            cp,
            QuickCommandCatalog.ByAction(OcppAction.StopTransaction),
            new QuickCommandParameters { TransactionId = 999, MeterWh = 1234 },
            lines.Add);

        Assert.NotNull(raw);
        var payload = OcppJson.ParseFrame(raw!).Payload!;
        Assert.Equal(999, payload["transactionId"]!.GetValue<int>());
        Assert.Equal(1234, payload["meterStop"]!.GetValue<int>());
        Assert.Contains(lines, l => l.StartsWith("←")); // the CSMS answered
        Assert.Null(cp.GetConnector(1)!.ActiveTransaction); // local state untouched
    }

    [Fact]
    public async Task QuickCommand_Repeat_SendsTheMessageSeveralTimes_AndDistortsIt()
    {
        await using var cp = NewChargePoint();

        var sent = new List<string>();
        cp.Log += e =>
        {
            if (e is { Direction: LogDirection.Outgoing, Action: OcppAction.StatusNotification } && e.Raw is { } r)
                lock (sent) sent.Add(r);
        };

        await cp.ConnectAsync();
        Assert.True(await WaitFor(() => cp.LastBootStatus == RegistrationStatus.Accepted));
        lock (sent) sent.Clear(); // drop the boot-time status notifications

        await QuickCommandRunner.RunAsync(
            cp,
            QuickCommandCatalog.ByAction(OcppAction.StatusNotification),
            new QuickCommandParameters
            {
                ConnectorId = 1, RepeatCount = 3, RepeatIntervalMs = 0,
                Distortion = Distortion.DropField, DistortionField = "status",
            },
            _ => { });

        List<string> frames;
        lock (sent) frames = sent.ToList();

        Assert.Equal(3, frames.Count);
        foreach (var frame in frames)
        {
            var payload = OcppJson.ParseFrame(frame).Payload!;
            Assert.Null(payload["status"]);          // deliberately missing
            Assert.NotNull(payload["connectorId"]);  // the rest is intact
        }
    }

    [Fact]
    public async Task QuickCommand_Session_TracksTransactionIdAndMeter()
    {
        await using var cp = NewChargePoint();
        await cp.ConnectAsync();
        Assert.True(await WaitFor(() => cp.LastBootStatus == RegistrationStatus.Accepted));

        var session = new QuickCommandParameters
        {
            ConnectorId = 1, IdTag = "SESSION-TAG", TransactionId = 0, MeterWh = 0,
            MeterIncrementWh = 1000, AdvanceMeterOnMeterValues = true,
        };
        var updates = 0;

        // StartTransaction adopts the transaction id the Central System hands out.
        await QuickCommandRunner.RunAsync(cp, QuickCommandCatalog.ByAction(OcppAction.StartTransaction),
            session, _ => { }, _ => updates++);
        Assert.True(session.TransactionId > 0);
        Assert.Equal(1, updates);

        // Each MeterValues advances the register and reports it under the live transaction.
        string? lastMeterValues = null;
        cp.Log += e => { if (e is { Direction: LogDirection.Outgoing, Action: OcppAction.MeterValues }) lastMeterValues = e.Raw; };

        session.RepeatCount = 3;
        session.RepeatIntervalMs = 0;
        await QuickCommandRunner.RunAsync(cp, QuickCommandCatalog.ByAction(OcppAction.MeterValues),
            session, _ => { }, _ => updates++);

        Assert.Equal(3000, session.MeterWh);
        Assert.Equal(4, updates);

        var payload = OcppJson.ParseFrame(lastMeterValues!).Payload!;
        Assert.Equal(session.TransactionId, payload["transactionId"]!.GetValue<int>());
        var energy = payload["meterValue"]![0]!["sampledValue"]!.AsArray()
            .Where(s => s!["measurand"]!.GetValue<string>() == "Energy.Active.Import.Register")
            .Sum(s => int.Parse(s!["value"]!.GetValue<string>()));
        Assert.Equal(3000, energy);
    }

    [Fact]
    public async Task Scenario_CiftStartTransaction_AyniBaslangicla_beklemeden_gonderir_ve_sonucu_raporlar()
    {
        await using var cp = NewChargePoint();
        await cp.ConnectAsync();
        Assert.True(await WaitFor(() => cp.LastBootStatus == RegistrationStatus.Accepted));

        var starts = new ConcurrentQueue<string>();
        cp.Log += e => { if (e is { Direction: LogDirection.Outgoing, Action: OcppAction.StartTransaction }) starts.Enqueue(e.Raw); };
        var rapor = new ConcurrentQueue<string>();

        var scenario = QuickScenarioCatalog.All.Single(s => s.Title == "Çift StartTransaction");
        await QuickCommandRunner.RunScenarioAsync(cp, scenario,
            new QuickCommandParameters { ConnectorId = 1, IdTag = "CIFT-TAG", MeterWh = 7203258 }, rapor.Enqueue);

        var payloads = starts.Select(r => OcppJson.ParseFrame(r).Payload!).ToList();
        Assert.Equal(2, payloads.Count);
        Assert.Equal(payloads[0]["timestamp"]!.ToString(), payloads[1]["timestamp"]!.ToString());
        Assert.Equal(payloads[0]["meterStart"]!.ToString(), payloads[1]["meterStart"]!.ToString());
        Assert.Equal("CIFT-TAG", payloads[1]["idTag"]!.GetValue<string>());

        // Test CSMS'i her StartTransaction'a yeni numara verir (tekrar korumasi yok): sonuc "farkli" raporlanmali.
        Assert.Contains(rapor, l => l.StartsWith("✖ Sonuç: farklı transactionId'ler alındı"));
    }

    [Fact]
    public async Task QuickCommand_StatusNotification_UpdatesTheConnector()
    {
        await using var cp = NewChargePoint();
        await cp.ConnectAsync();
        Assert.True(await WaitFor(() => cp.LastBootStatus == RegistrationStatus.Accepted));
        Assert.Equal(ChargePointStatus.Available, cp.GetConnector(2)!.Status);

        await QuickCommandRunner.RunAsync(cp, QuickCommandCatalog.ByAction(OcppAction.StatusNotification),
            new QuickCommandParameters
            {
                ConnectorId = 2,
                Status = ChargePointStatus.SuspendedEV,
                ErrorCode = ChargePointErrorCode.HighTemperature,
            },
            _ => { });

        Assert.Equal(ChargePointStatus.SuspendedEV, cp.GetConnector(2)!.Status);
        Assert.Equal(ChargePointErrorCode.HighTemperature, cp.GetConnector(2)!.ErrorCode);
        Assert.Equal(ChargePointStatus.Available, cp.GetConnector(1)!.Status); // other connectors untouched
    }

    // ---- In-process CSMS ----

    private sealed class TestCsms : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly ConcurrentDictionary<string, WsPeer> _peers = new();
        private int _txId = 1000;
        public int BootCount;

        public TestCsms(int port) => _listener.Prefixes.Add($"http://localhost:{port}/");

        public void Start()
        {
            _listener.Start();
            _ = Task.Run(AcceptLoop);
        }

        private async Task AcceptLoop()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }
                if (!ctx.Request.IsWebSocketRequest) { ctx.Response.StatusCode = 400; ctx.Response.Close(); continue; }

                var cpId = ctx.Request.Url!.Segments.Last().Trim('/');
                var wsCtx = await ctx.AcceptWebSocketAsync("ocpp1.6");
                var peer = new WsPeer(wsCtx.WebSocket, this);
                _peers[cpId] = peer;
                _ = Task.Run(() => peer.RunAsync());
            }
        }

        public async Task<OcppFrame> CallChargePointAsync(string cpId, string action, object payload)
        {
            var peer = await WaitPeer(cpId);
            return await peer.CallAsync(action, payload);
        }

        private async Task<WsPeer> WaitPeer(string cpId)
        {
            for (int i = 0; i < 100 && !_peers.ContainsKey(cpId); i++) await Task.Delay(50);
            return _peers[cpId];
        }

        internal object Respond(string action) => action switch
        {
            OcppAction.BootNotification => Boot(),
            OcppAction.Heartbeat => new HeartbeatResponse { CurrentTime = DateTimeOffset.UtcNow },
            OcppAction.Authorize => new AuthorizeResponse { IdTagInfo = new IdTagInfo { Status = AuthorizationStatus.Accepted } },
            OcppAction.StartTransaction => new StartTransactionResponse { TransactionId = Interlocked.Increment(ref _txId), IdTagInfo = new IdTagInfo { Status = AuthorizationStatus.Accepted } },
            OcppAction.StopTransaction => new StopTransactionResponse { IdTagInfo = new IdTagInfo { Status = AuthorizationStatus.Accepted } },
            OcppAction.DataTransfer => new DataTransferResponse { Status = DataTransferStatus.Accepted },
            _ => EmptyOk(action),
        };

        private BootNotificationResponse Boot()
        {
            Interlocked.Increment(ref BootCount);
            return new BootNotificationResponse { CurrentTime = DateTimeOffset.UtcNow, Interval = 300, Status = RegistrationStatus.Accepted };
        }

        private static object EmptyOk(string action) => action switch
        {
            OcppAction.StatusNotification => new StatusNotificationResponse(),
            OcppAction.MeterValues => new MeterValuesResponse(),
            OcppAction.DiagnosticsStatusNotification => new DiagnosticsStatusNotificationResponse(),
            OcppAction.FirmwareStatusNotification => new FirmwareStatusNotificationResponse(),
            _ => throw new OcppCallErrorException(OcppErrorCode.NotImplemented, action),
        };

        public async ValueTask DisposeAsync()
        {
            try { _listener.Stop(); _listener.Close(); } catch { }
            await Task.CompletedTask;
        }

        private sealed class WsPeer
        {
            private readonly WebSocket _ws;
            private readonly TestCsms _owner;
            private readonly SemaphoreSlim _send = new(1, 1);
            private readonly ConcurrentDictionary<string, TaskCompletionSource<OcppFrame>> _pending = new();

            public WsPeer(WebSocket ws, TestCsms owner) { _ws = ws; _owner = owner; }

            public async Task RunAsync()
            {
                var buffer = new byte[8192];
                while (_ws.State == WebSocketState.Open)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                        if (r.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buffer, 0, r.Count);
                    } while (!r.EndOfMessage);

                    var frame = OcppJson.ParseFrame(Encoding.UTF8.GetString(ms.ToArray()));
                    if (frame.MessageType == MessageType.Call)
                    {
                        var resp = _owner.Respond(frame.Action!);
                        await SendAsync(OcppJson.SerializeCallResult(frame.UniqueId, resp));
                    }
                    else if (_pending.TryRemove(frame.UniqueId, out var tcs))
                    {
                        tcs.TrySetResult(frame);
                    }
                }
            }

            public async Task<OcppFrame> CallAsync(string action, object payload)
            {
                var id = Guid.NewGuid().ToString("N");
                var tcs = new TaskCompletionSource<OcppFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending[id] = tcs;
                await SendAsync(OcppJson.SerializeCall(id, action, payload));
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using (cts.Token.Register(() => tcs.TrySetCanceled()))
                    return await tcs.Task;
            }

            private async Task SendAsync(string raw)
            {
                var bytes = Encoding.UTF8.GetBytes(raw);
                await _send.WaitAsync();
                try { await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None); }
                finally { _send.Release(); }
            }
        }
    }
}
