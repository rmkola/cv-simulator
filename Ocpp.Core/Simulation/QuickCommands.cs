using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ocpp.Core.Domain;
using Ocpp.Core.Messages;
using Ocpp.Core.Protocol;
using Ocpp.Core.Types;

namespace Ocpp.Core.Simulation;

/// <summary>
/// One-click CP→CS commands used to reproduce badly behaving field devices. Unlike the operations on
/// <see cref="ChargePoint"/>, these bypass the domain state machine entirely: the payload is built from
/// the user's parameters and put on the wire as-is, so out-of-order, duplicated, stale or malformed
/// messages can be sent on purpose to see how the Central System reacts.
/// </summary>
public sealed record QuickCommand(
    string Action,
    string Title,
    string Group,
    string[] RequiredKeys,
    Func<QuickCommandParameters, ChargePointSettings, object> BuildRequest);

/// <summary>A deliberate corruption applied to a payload just before it is sent.</summary>
public enum Distortion
{
    /// <summary>Send the payload exactly as built (spec compliant).</summary>
    None,

    /// <summary>Remove a field (the named one, or the command's first required field).</summary>
    DropField,

    /// <summary>Swap value types: numbers become strings and numeric strings become numbers.</summary>
    WrongTypes,

    /// <summary>Add a field the Central System does not know about.</summary>
    UnknownField,

    /// <summary>Replace every timestamp with a non-ISO-8601 string.</summary>
    BadTimestamp,

    /// <summary>Send an empty object instead of the payload.</summary>
    EmptyPayload,

    /// <summary>Null out every top-level value.</summary>
    NullValues,
}

/// <summary>Turkish labels for <see cref="Distortion"/>, in the order the UI lists them.</summary>
public static class DistortionLabels
{
    public static readonly IReadOnlyList<(Distortion Kind, string Label)> All = new[]
    {
        (Distortion.None, "Yok (spec uyumlu)"),
        (Distortion.DropField, "Zorunlu alanı çıkar"),
        (Distortion.WrongTypes, "Alan tiplerini boz"),
        (Distortion.UnknownField, "Bilinmeyen alan ekle"),
        (Distortion.BadTimestamp, "Zaman damgasını boz"),
        (Distortion.EmptyPayload, "Boş payload {}"),
        (Distortion.NullValues, "Tüm alanları null yap"),
    };
}

/// <summary>Shared inputs for every quick command; the UI edits one instance of this.</summary>
public sealed class QuickCommandParameters
{
    public int ConnectorId { get; set; } = 1;
    public string IdTag { get; set; } = "RFID-001";
    public int TransactionId { get; set; } = 1;
    public int MeterWh { get; set; }
    public double PowerW { get; set; } = 11000;

    /// <summary>State of charge; omitted from MeterValues when zero (real meters often do not report it).</summary>
    public double SoCPercent { get; set; }

    /// <summary>Wh added to <see cref="MeterWh"/> before every MeterValues send (session metering).</summary>
    public int MeterIncrementWh { get; set; } = 1000;

    /// <summary>When set, MeterValues advances <see cref="MeterWh"/> by <see cref="MeterIncrementWh"/> per send.</summary>
    public bool AdvanceMeterOnMeterValues { get; set; }

    public ChargePointStatus Status { get; set; } = ChargePointStatus.Available;
    public ChargePointErrorCode ErrorCode { get; set; } = ChargePointErrorCode.NoError;
    public Reason StopReason { get; set; } = Reason.Local;
    public ReadingContext MeterContext { get; set; } = ReadingContext.SamplePeriodic;
    public DiagnosticsStatus DiagnosticsStatus { get; set; } = DiagnosticsStatus.Idle;
    public FirmwareStatus FirmwareStatus { get; set; } = FirmwareStatus.Idle;

    public string VendorId { get; set; } = "CW";
    public string MessageId { get; set; } = "ping";
    public string Data { get; set; } = "hello";

    /// <summary>Clock skew in seconds applied to every generated timestamp (negative = in the past).</summary>
    public int TimestampOffsetSeconds { get; set; }

    /// <summary>How many times a single click sends the message (burst/flood testing).</summary>
    public int RepeatCount { get; set; } = 1;

    /// <summary>Delay between repeats, in milliseconds.</summary>
    public int RepeatIntervalMs { get; set; } = 250;

    public Distortion Distortion { get; set; } = Distortion.None;

    /// <summary>Field name for <see cref="Distortion.DropField"/>; empty = the command's first required field.</summary>
    public string? DistortionField { get; set; }

    /// <summary>Doluysa her mesaj bu zaman damgasını taşır (senaryo adımları aynı başlangıcı göndersin diye).</summary>
    public DateTimeOffset? FixedTimestamp { get; set; }

    public DateTimeOffset Timestamp => FixedTimestamp ?? DateTimeOffset.UtcNow.AddSeconds(TimestampOffsetSeconds);

    public QuickCommandParameters Copy() => (QuickCommandParameters)MemberwiseClone();
}

/// <summary>The CP→CS messages a Charge Point can send, one entry per button in the UI.</summary>
public static class QuickCommandCatalog
{
    public const string GroupLifecycle = "Kayıt / Yaşam Döngüsü";
    public const string GroupTransaction = "Transaction";
    public const string GroupStatus = "Durum & Ölçüm";
    public const string GroupFirmware = "Firmware & Diagnostics";

    public static readonly IReadOnlyList<QuickCommand> All = new[]
    {
        new QuickCommand(OcppAction.BootNotification, "BootNotification Gönder", GroupLifecycle,
            new[] { "chargePointVendor", "chargePointModel" },
            (_, s) => new BootNotificationRequest
            {
                ChargePointVendor = s.ChargePointVendor,
                ChargePointModel = s.ChargePointModel,
                ChargePointSerialNumber = s.ChargePointSerialNumber,
                ChargeBoxSerialNumber = s.ChargeBoxSerialNumber,
                FirmwareVersion = s.FirmwareVersion,
                Iccid = s.Iccid,
                Imsi = s.Imsi,
                MeterType = s.MeterType,
                MeterSerialNumber = s.MeterSerialNumber,
            }),

        new QuickCommand(OcppAction.Heartbeat, "Heartbeat Gönder", GroupLifecycle,
            Array.Empty<string>(),
            (_, _) => new HeartbeatRequest()),

        new QuickCommand(OcppAction.Authorize, "Authorize Gönder", GroupLifecycle,
            new[] { "idTag" },
            (p, _) => new AuthorizeRequest { IdTag = p.IdTag }),

        new QuickCommand(OcppAction.DataTransfer, "DataTransfer Gönder", GroupLifecycle,
            new[] { "vendorId" },
            (p, _) => new DataTransferRequest { VendorId = p.VendorId, MessageId = p.MessageId, Data = p.Data }),

        new QuickCommand(OcppAction.StartTransaction, "StartTransaction Gönder", GroupTransaction,
            new[] { "connectorId", "idTag", "meterStart", "timestamp" },
            (p, _) => new StartTransactionRequest
            {
                ConnectorId = p.ConnectorId,
                IdTag = p.IdTag,
                MeterStart = p.MeterWh,
                Timestamp = p.Timestamp,
            }),

        new QuickCommand(OcppAction.StopTransaction, "StopTransaction Gönder", GroupTransaction,
            new[] { "transactionId", "meterStop", "timestamp" },
            (p, _) => new StopTransactionRequest
            {
                TransactionId = p.TransactionId,
                IdTag = p.IdTag,
                MeterStop = p.MeterWh,
                Timestamp = p.Timestamp,
                Reason = p.StopReason,
            }),

        new QuickCommand(OcppAction.StatusNotification, "StatusNotification Gönder", GroupStatus,
            new[] { "connectorId", "errorCode", "status" },
            (p, _) => new StatusNotificationRequest
            {
                ConnectorId = p.ConnectorId,
                ErrorCode = p.ErrorCode,
                Status = p.Status,
                Timestamp = p.Timestamp,
            }),

        new QuickCommand(OcppAction.MeterValues, "MeterValues Gönder", GroupStatus,
            new[] { "connectorId", "meterValue" },
            (p, _) => new MeterValuesRequest
            {
                ConnectorId = p.ConnectorId,
                TransactionId = p.TransactionId > 0 ? p.TransactionId : null,
                MeterValue = { BuildMeterValue(p) },
            }),

        new QuickCommand(OcppAction.DiagnosticsStatusNotification, "DiagnosticsStatusNotification Gönder", GroupFirmware,
            new[] { "status" },
            (p, _) => new DiagnosticsStatusNotificationRequest { Status = p.DiagnosticsStatus }),

        new QuickCommand(OcppAction.FirmwareStatusNotification, "FirmwareStatusNotification Gönder", GroupFirmware,
            new[] { "status" },
            (p, _) => new FirmwareStatusNotificationRequest { Status = p.FirmwareStatus }),
    };

    public static QuickCommand ByAction(string action) =>
        All.FirstOrDefault(c => c.Action == action)
        ?? throw new ArgumentException($"Unknown quick command '{action}'.", nameof(action));

    /// <summary>Group titles in catalog order.</summary>
    public static IReadOnlyList<string> Groups =>
        All.Select(c => c.Group).Distinct().ToList();

    /// <summary>Current the EVSE offers, in amperes (reported once, without a phase).</summary>
    private const double OfferedCurrentA = 32;

    /// <summary>Per-phase line voltages; slightly unbalanced like a real grid connection.</summary>
    private static readonly double[] PhaseVoltages = { 234.8, 232.9, 231.5 };

    /// <summary>Per-phase cabinet temperatures in Celsius.</summary>
    private static readonly double[] PhaseTemperatures = { 41.7, 41.0, 44.4 };

    private static readonly Phase[] Phases = { Phase.L1, Phase.L2, Phase.L3 };

    /// <summary>
    /// Builds a three-phase meter reading in the shape real CW cabinets emit: per-phase energy,
    /// voltage, current, temperature and power, plus the offered current. The energy and power
    /// registers are split across the phases so their sum matches the tracked session values.
    /// </summary>
    private static MeterValue BuildMeterValue(QuickCommandParameters p)
    {
        // Sample.Periodic is the spec default, so it is left out unless the user picked another context.
        var context = p.MeterContext == ReadingContext.SamplePeriodic ? (ReadingContext?)null : p.MeterContext;

        var energy = SplitAcrossPhases(p.MeterWh);
        var power = SplitAcrossPhases((int)Math.Round(p.PowerW));

        var mv = new MeterValue { Timestamp = p.Timestamp };

        for (int i = 0; i < 3; i++)
            mv.SampledValue.Add(Sample(energy[i].ToString(CultureInfo.InvariantCulture),
                Measurand.EnergyActiveImportRegister, UnitOfMeasure.Wh, Phases[i], context));

        for (int i = 0; i < 3; i++)
            mv.SampledValue.Add(Sample(PhaseVoltages[i].ToString("0.###", CultureInfo.InvariantCulture),
                Measurand.Voltage, UnitOfMeasure.V, Phases[i], context));

        for (int i = 0; i < 3; i++)
            mv.SampledValue.Add(Sample((power[i] / PhaseVoltages[i]).ToString("0.##", CultureInfo.InvariantCulture),
                Measurand.CurrentImport, UnitOfMeasure.A, Phases[i], context));

        for (int i = 0; i < 3; i++)
            mv.SampledValue.Add(Sample(PhaseTemperatures[i].ToString("0.##", CultureInfo.InvariantCulture),
                Measurand.Temperature, UnitOfMeasure.Celsius, Phases[i], context));

        for (int i = 0; i < 3; i++)
            mv.SampledValue.Add(Sample(power[i].ToString(CultureInfo.InvariantCulture),
                Measurand.PowerActiveImport, UnitOfMeasure.W, Phases[i], context));

        mv.SampledValue.Add(Sample(OfferedCurrentA.ToString("0.##", CultureInfo.InvariantCulture),
            Measurand.CurrentOffered, UnitOfMeasure.A, null, context));

        if (p.SoCPercent > 0)
            mv.SampledValue.Add(Sample(p.SoCPercent.ToString("0", CultureInfo.InvariantCulture),
                Measurand.SoC, UnitOfMeasure.Percent, null, context));

        return mv;
    }

    private static SampledValue Sample(string value, Measurand measurand, UnitOfMeasure unit, Phase? phase, ReadingContext? context) =>
        new() { Value = value, Measurand = measurand, Unit = unit, Phase = phase, Context = context };

    /// <summary>Splits a register value over three phases so the parts add up to the total exactly.</summary>
    private static int[] SplitAcrossPhases(int total)
    {
        var each = total / 3;
        return new[] { total - (2 * each), each, each };
    }
}

/// <summary>A step in a <see cref="QuickScenario"/>: one command, optionally with tweaked parameters.</summary>
public sealed record ScenarioStep(string Action, int DelayMsAfter = 300, Action<QuickCommandParameters>? Adjust = null);

/// <summary>
/// A canned sequence of messages reproducing a known misbehavior of real devices.
/// <paramref name="SameTimestamp"/>: bütün adımlar aynı zaman damgasını gönderir.
/// <paramref name="Concurrent"/>: adımlar birbirinin cevabı beklenmeden aynı anda gönderilir.
/// </summary>
public sealed record QuickScenario(string Title, string Description, IReadOnlyList<ScenarioStep> Steps,
    bool SameTimestamp = false, bool Concurrent = false);

/// <summary>Out-of-order / duplicated / stale message sequences seen from misbehaving Charge Points.</summary>
public static class QuickScenarioCatalog
{
    public static readonly IReadOnlyList<QuickScenario> All = new[]
    {
        new QuickScenario(
            "Start olmadan StopTransaction",
            "Hiç başlatılmamış bir transaction için StopTransaction gönderir.",
            new[] { new ScenarioStep(OcppAction.StopTransaction) }),

        new QuickScenario(
            "Çift StartTransaction",
            "Cevabı geç alan istasyonun tekrarı: aynı konnektör, kart, sayaç ve zaman damgasıyla iki StartTransaction'ı "
            + "ilkinin cevabını beklemeden gönderir. İki cevap aynı transactionId'yi taşımalı (Tx 211203/211205).",
            new[]
            {
                new ScenarioStep(OcppAction.StartTransaction, 0),
                new ScenarioStep(OcppAction.StartTransaction, 0),
            },
            SameTimestamp: true,
            Concurrent: true),

        new QuickScenario(
            "Aynı transaction'ı iki kez durdur",
            "Aynı transactionId için iki StopTransaction gönderir.",
            new[]
            {
                new ScenarioStep(OcppAction.StopTransaction),
                new ScenarioStep(OcppAction.StopTransaction),
            }),

        new QuickScenario(
            "Stop sonrası MeterValues",
            "Transaction durdurulduktan sonra aynı transactionId ile MeterValues gönderir.",
            new[]
            {
                new ScenarioStep(OcppAction.StopTransaction),
                new ScenarioStep(OcppAction.MeterValues),
            }),

        new QuickScenario(
            "Boot olmadan Heartbeat + MeterValues",
            "BootNotification göndermeden doğrudan Heartbeat ve MeterValues gönderir.",
            new[]
            {
                new ScenarioStep(OcppAction.Heartbeat),
                new ScenarioStep(OcppAction.MeterValues),
            }),

        new QuickScenario(
            "Durum zıplaması (Charging → Available → Charging)",
            "Ara durumları atlayan tutarsız StatusNotification dizisi gönderir.",
            new[]
            {
                new ScenarioStep(OcppAction.StatusNotification, 300, p => p.Status = ChargePointStatus.Charging),
                new ScenarioStep(OcppAction.StatusNotification, 300, p => p.Status = ChargePointStatus.Available),
                new ScenarioStep(OcppAction.StatusNotification, 300, p => p.Status = ChargePointStatus.Charging),
            }),

        new QuickScenario(
            "Transaction'sız Charging durumu",
            "Açık bir transaction olmadan Charging bildirir ve ölçüm gönderir.",
            new[]
            {
                new ScenarioStep(OcppAction.StatusNotification, 300, p => p.Status = ChargePointStatus.Charging),
                new ScenarioStep(OcppAction.MeterValues, 300, p => p.TransactionId = 0),
            }),

        new QuickScenario(
            "Eski zaman damgalı MeterValues (1 saat geride)",
            "Saati geri kalmış bir cihazın gönderdiği ölçümü taklit eder.",
            new[]
            {
                new ScenarioStep(OcppAction.MeterValues, 300, p => p.TimestampOffsetSeconds -= 3600),
            }),

        new QuickScenario(
            "Geriye giden sayaç değeri",
            "Önce yüksek, sonra düşük sayaç değeriyle iki ölçüm gönderir.",
            new[]
            {
                new ScenarioStep(OcppAction.MeterValues, 400, p => p.MeterWh += 10_000),
                new ScenarioStep(OcppAction.MeterValues, 400, p => p.MeterWh = Math.Max(0, p.MeterWh - 5_000)),
            }),

        new QuickScenario(
            "StatusNotification fırtınası (10x)",
            "Available/Charging arasında hızlıca 10 durum bildirimi gönderir.",
            Enumerable.Range(0, 10)
                .Select(i => new ScenarioStep(OcppAction.StatusNotification, 100,
                    p => p.Status = i % 2 == 0 ? ChargePointStatus.Charging : ChargePointStatus.Available))
                .ToList()),

        new QuickScenario(
            "Boot fırtınası (5x)",
            "Cihazın sürekli yeniden başlamasını taklit ederek 5 BootNotification gönderir.",
            Enumerable.Repeat(new ScenarioStep(OcppAction.BootNotification, 200), 5).ToList()),
    };
}

/// <summary>Builds the payloads, applies the selected <see cref="Distortion"/> and puts them on the wire.</summary>
public static class QuickCommandRunner
{
    /// <summary>An unexpected field name injected by <see cref="Distortion.UnknownField"/>.</summary>
    public const string UnknownFieldName = "cwSimUnexpected";

    /// <summary>The unparseable value <see cref="Distortion.BadTimestamp"/> writes (a dead-RTC device).</summary>
    public const string BrokenTimestamp = "0000-00-00T99:99:99";

    /// <summary>Builds the request payload for a command, including any deliberate corruption.</summary>
    public static JsonObject BuildPayload(QuickCommand command, QuickCommandParameters p, ChargePointSettings settings)
    {
        var request = command.BuildRequest(p, settings);
        var json = JsonSerializer.Serialize(request, request.GetType(), OcppJson.Options);
        var payload = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        return Distort(payload, command, p);
    }

    /// <summary>
    /// Sends one command, repeated <see cref="QuickCommandParameters.RepeatCount"/> times. Every request,
    /// response and error is pushed to <paramref name="report"/> (called from a background thread — marshal
    /// it to the UI yourself). Send failures never abort the burst. Session state (meter register,
    /// transaction id) is written back into <paramref name="p"/> and announced via
    /// <paramref name="onSessionChanged"/> so the UI can follow along.
    /// </summary>
    public static async Task RunAsync(
        ChargePoint cp, QuickCommand command, QuickCommandParameters p, Action<string> report,
        Action<QuickCommandParameters>? onSessionChanged = null, CancellationToken ct = default)
    {
        var count = Math.Max(1, p.RepeatCount);
        for (int i = 1; i <= count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var label = count > 1 ? $"{command.Action} [{i}/{count}]" : command.Action;
            var update = await SendOnceAsync(cp, command, p, label, report, ct).ConfigureAwait(false);
            if (update.ChangedSession) onSessionChanged?.Invoke(p);

            if (i < count && p.RepeatIntervalMs > 0)
                await Task.Delay(p.RepeatIntervalMs, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs every step of a scenario in order. Each step gets its own copy of the parameters so a step's
    /// tweak stays local, but session results (advanced meter, transaction id from the response) are
    /// carried back into <paramref name="p"/>.
    /// </summary>
    public static async Task RunScenarioAsync(
        ChargePoint cp, QuickScenario scenario, QuickCommandParameters p, Action<string> report,
        Action<QuickCommandParameters>? onSessionChanged = null, CancellationToken ct = default)
    {
        report($"▶ Senaryo: {scenario.Title} — {scenario.Description}");

        // Adımlar aynı başlangıcı göndersin: zaman damgası bir kez alınır (saniyeye kırpılır, cihazlar böyle yollar).
        var basis = p.Copy();
        if (scenario.SameTimestamp)
        {
            var now = DateTimeOffset.UtcNow.AddSeconds(p.TimestampOffsetSeconds);
            basis.FixedTimestamp = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero);
        }

        if (scenario.Concurrent)
        {
            await RunConcurrentAsync(cp, scenario, basis, p, report, onSessionChanged, ct).ConfigureAwait(false);
            report($"■ Senaryo tamamlandı: {scenario.Title}");
            return;
        }

        for (int i = 0; i < scenario.Steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var step = scenario.Steps[i];
            var stepParams = basis.Copy();
            stepParams.MeterWh = p.MeterWh;
            stepParams.TransactionId = p.TransactionId;
            step.Adjust?.Invoke(stepParams);
            stepParams.RepeatCount = 1;

            var command = QuickCommandCatalog.ByAction(step.Action);
            var update = await SendOnceAsync(cp, command, stepParams, $"{command.Action} [adım {i + 1}/{scenario.Steps.Count}]", report, ct)
                .ConfigureAwait(false);

            if (update.ChangedSession)
            {
                p.MeterWh = Math.Max(0, p.MeterWh + update.MeterDeltaWh);
                if (update.TransactionId is int tx) p.TransactionId = tx;
                onSessionChanged?.Invoke(p);
            }

            if (i < scenario.Steps.Count - 1 && step.DelayMsAfter > 0)
                await Task.Delay(step.DelayMsAfter, ct).ConfigureAwait(false);
        }
        report($"■ Senaryo tamamlandı: {scenario.Title}");
    }

    /// <summary>
    /// Adımları birbirinin cevabını beklemeden aynı anda gönderir. Birden fazla StartTransaction varsa cevaplardaki
    /// transactionId'ler karşılaştırılıp raporlanır: aynıysa tekrar gelen mesaj yeni işlem açmamış demektir.
    /// </summary>
    private static async Task RunConcurrentAsync(
        ChargePoint cp, QuickScenario scenario, QuickCommandParameters basis, QuickCommandParameters p,
        Action<string> report, Action<QuickCommandParameters>? onSessionChanged, CancellationToken ct)
    {
        var gonderimler = scenario.Steps.Select((step, i) =>
        {
            var stepParams = basis.Copy();
            step.Adjust?.Invoke(stepParams);
            stepParams.RepeatCount = 1;
            var command = QuickCommandCatalog.ByAction(step.Action);
            return SendOnceAsync(cp, command, stepParams, $"{command.Action} [eşzamanlı {i + 1}/{scenario.Steps.Count}]", report, ct);
        }).ToList();
        var updates = await Task.WhenAll(gonderimler).ConfigureAwait(false);

        var txIds = updates.Where(u => u.TransactionId is not null).Select(u => u.TransactionId!.Value).ToList();
        if (scenario.Steps.Count(s => s.Action == OcppAction.StartTransaction) > 1)
        {
            if (txIds.Count < 2)
                report("✖ Sonuç: cevaplardan transactionId okunamadı; karşılaştırma yapılamadı.");
            else if (txIds.Distinct().Count() == 1)
                report($"✔ Sonuç: iki StartTransaction aynı transactionId'yi aldı ({txIds[0]}); çift işlem açılmadı.");
            else
                report($"✖ Sonuç: farklı transactionId'ler alındı ({string.Join(", ", txIds)}); çift işlem açıldı.");
        }

        if (txIds.Count > 0)
        {
            p.TransactionId = txIds[0];
            onSessionChanged?.Invoke(p);
        }
    }

    /// <summary>Sends a hand-written action name (unknown to the Central System) with a free payload.</summary>
    public static async Task SendUnknownActionAsync(
        ChargePoint cp, string action, string payloadJson, Action<string> report, CancellationToken ct = default)
    {
        report($"→ {action}\n{payloadJson}");
        try
        {
            var response = await cp.SendRawAsync(action, payloadJson, ct).ConfigureAwait(false);
            report($"← {action}: {(string.IsNullOrWhiteSpace(response) ? "(boş yanıt)" : Compact(response))}");
        }
        catch (Exception ex)
        {
            report($"✖ {action}: {ex.Message}");
        }
    }

    /// <summary>What one send changed in the session, so callers can carry it back to their own state.</summary>
    private readonly record struct SessionUpdate(int MeterDeltaWh = 0, int? TransactionId = null)
    {
        public bool ChangedSession => MeterDeltaWh != 0 || TransactionId is not null;
    }

    private static async Task<SessionUpdate> SendOnceAsync(
        ChargePoint cp, QuickCommand command, QuickCommandParameters p, string label, Action<string> report, CancellationToken ct)
    {
        var meterDelta = 0;
        if (command.Action == OcppAction.MeterValues && p.AdvanceMeterOnMeterValues && p.MeterIncrementWh != 0)
        {
            var advanced = Math.Max(0, p.MeterWh + p.MeterIncrementWh);
            meterDelta = advanced - p.MeterWh;
            p.MeterWh = advanced;
        }

        string json;
        try
        {
            json = BuildPayload(command, p, cp.Settings).ToJsonString(OcppJson.PrettyOptions);
        }
        catch (Exception ex)
        {
            report($"✖ {label}: payload oluşturulamadı — {ex.Message}");
            return new SessionUpdate(meterDelta);
        }

        report($"→ {label}\n{json}");
        try
        {
            var response = await cp.SendRawAsync(command.Action, json, ct).ConfigureAwait(false);
            report($"← {label}: {(string.IsNullOrWhiteSpace(response) ? "(boş yanıt)" : Compact(response))}");

            // The connector grid should show whatever status the device just claimed.
            if (command.Action == OcppAction.StatusNotification && ReflectStatusOnConnector(cp, p))
                report($"  · Konnektör {p.ConnectorId} → {p.Status} ({p.ErrorCode})");

            if (command.Action == OcppAction.StartTransaction && ReadTransactionId(response) is int tx)
            {
                p.TransactionId = tx;
                report($"  · Oturum: transactionId = {tx}");
                return new SessionUpdate(meterDelta, tx);
            }
        }
        catch (Exception ex)
        {
            report($"✖ {label}: {ex.Message}");
        }
        return new SessionUpdate(meterDelta);
    }

    /// <summary>
    /// Mirrors a sent StatusNotification onto the connector so the Connectors tab agrees with what the
    /// Central System was told. Writes the state directly — it must not trigger another notification.
    /// </summary>
    private static bool ReflectStatusOnConnector(ChargePoint cp, QuickCommandParameters p)
    {
        var connector = cp.GetConnector(p.ConnectorId);
        if (connector is null) return false;

        connector.Status = p.Status;
        connector.ErrorCode = p.ErrorCode;
        cp.RaiseStateChanged();
        return true;
    }

    /// <summary>Reads the transaction id out of a StartTransaction.conf, tolerating snake_case backends.</summary>
    private static int? ReadTransactionId(string responseJson)
    {
        try
        {
            if (JsonNode.Parse(string.IsNullOrWhiteSpace(responseJson) ? "{}" : responseJson) is not JsonObject o)
                return null;

            foreach (var (key, value) in o)
            {
                if (!key.Replace("_", "").Equals("transactionid", StringComparison.OrdinalIgnoreCase)) continue;
                if (value is not JsonValue v) return null;
                if (v.TryGetValue<int>(out var number)) return number;
                if (v.TryGetValue<string>(out var text) && int.TryParse(text, out var parsed)) return parsed;
            }
        }
        catch { /* a malformed response simply carries no session info */ }
        return null;
    }

    /// <summary>Collapses a pretty-printed response onto one line so the transcript stays readable.</summary>
    private static string Compact(string json) =>
        string.Join(" ", json.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));

    // ------------------------------------------------------------------ distortions

    private static JsonObject Distort(JsonObject payload, QuickCommand command, QuickCommandParameters p)
    {
        switch (p.Distortion)
        {
            case Distortion.None:
                return payload;

            case Distortion.EmptyPayload:
                return new JsonObject();

            case Distortion.DropField:
            {
                var wanted = string.IsNullOrWhiteSpace(p.DistortionField)
                    ? command.RequiredKeys.FirstOrDefault()
                    : p.DistortionField.Trim();
                if (wanted is not null && FindKey(payload, wanted) is string key)
                    payload.Remove(key);
                return payload;
            }

            case Distortion.UnknownField:
                payload[UnknownFieldName] = "unexpected";
                return payload;

            case Distortion.NullValues:
            {
                foreach (var key in payload.Select(kv => kv.Key).ToList())
                    payload[key] = null;
                return payload;
            }

            case Distortion.BadTimestamp:
            {
                if (!BreakTimestamps(payload))
                    payload["timestamp"] = BrokenTimestamp;
                return payload;
            }

            case Distortion.WrongTypes:
                return SwapTypes(payload) as JsonObject ?? payload;

            default:
                return payload;
        }
    }

    private static string? FindKey(JsonObject payload, string name) =>
        payload.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Replaces every "timestamp" value (at any depth) with a broken one. True if any was found.</summary>
    private static bool BreakTimestamps(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
            {
                var found = false;
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    if (string.Equals(key, "timestamp", StringComparison.OrdinalIgnoreCase))
                    {
                        o[key] = BrokenTimestamp;
                        found = true;
                    }
                    else if (BreakTimestamps(o[key]))
                    {
                        found = true;
                    }
                }
                return found;
            }
            case JsonArray a:
            {
                var found = false;
                foreach (var item in a)
                    if (BreakTimestamps(item)) found = true;
                return found;
            }
            default:
                return false;
        }
    }

    /// <summary>Rebuilds the tree with numbers sent as strings and numeric strings sent as numbers.</summary>
    private static JsonNode? SwapTypes(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
            {
                var result = new JsonObject();
                foreach (var kv in o)
                    result[kv.Key] = SwapTypes(kv.Value?.DeepClone());
                return result;
            }
            case JsonArray a:
            {
                var result = new JsonArray();
                foreach (var item in a)
                    result.Add(SwapTypes(item?.DeepClone()));
                return result;
            }
            case JsonValue v:
            {
                if (v.TryGetValue<bool>(out var b))
                    return JsonValue.Create(b ? "true" : "false");
                if (v.TryGetValue<double>(out var number))
                    return JsonValue.Create(number.ToString(CultureInfo.InvariantCulture));
                if (v.TryGetValue<string>(out var text) && text is not null
                    && double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
                    return JsonValue.Create(parsed);
                return v.DeepClone();
            }
            default:
                return node;
        }
    }
}
