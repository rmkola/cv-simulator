using System.Globalization;
using System.Text.Json.Nodes;
using Ocpp.Core.Domain;
using Ocpp.Core.Messages;
using Ocpp.Core.Simulation;
using Ocpp.Core.Types;
using Xunit;

namespace Ocpp.Core.Tests;

/// <summary>Payload building and the deliberate corruptions behind the "Hızlı Komutlar" tab.</summary>
public class QuickCommandTests
{
    private static readonly ChargePointSettings Settings = new()
    {
        ChargePointVendor = "CW Enerji",
        ChargePointModel = "CW-SIM-1",
        ChargePointSerialNumber = "SIM-0001",
    };

    private static JsonObject Build(string action, QuickCommandParameters p) =>
        QuickCommandRunner.BuildPayload(QuickCommandCatalog.ByAction(action), p, Settings);

    [Fact]
    public void EveryCatalogCommand_BuildsAPayload()
    {
        var p = new QuickCommandParameters();
        foreach (var command in QuickCommandCatalog.All)
            Assert.NotNull(QuickCommandRunner.BuildPayload(command, p, Settings));
    }

    [Fact]
    public void StatusNotification_UsesTheEditedParameters()
    {
        var node = Build(OcppAction.StatusNotification, new QuickCommandParameters
        {
            ConnectorId = 2,
            Status = ChargePointStatus.SuspendedEV,
            ErrorCode = ChargePointErrorCode.HighTemperature,
        });

        Assert.Equal(2, node["connectorId"]!.GetValue<int>());
        Assert.Equal("SuspendedEV", node["status"]!.GetValue<string>());
        Assert.Equal("HighTemperature", node["errorCode"]!.GetValue<string>());
        Assert.NotNull(node["timestamp"]);
    }

    [Fact]
    public void StopTransaction_CanBeSentForAnyTransactionId()
    {
        // No state machine involved: a Stop for a transaction that was never started still builds.
        var node = Build(OcppAction.StopTransaction, new QuickCommandParameters
        {
            TransactionId = 4242, MeterWh = 7500, StopReason = Reason.PowerLoss,
        });

        Assert.Equal(4242, node["transactionId"]!.GetValue<int>());
        Assert.Equal(7500, node["meterStop"]!.GetValue<int>());
        Assert.Equal("PowerLoss", node["reason"]!.GetValue<string>());
    }

    [Fact]
    public void MeterValues_OmitsTransactionId_WhenZero()
    {
        var withTx = Build(OcppAction.MeterValues, new QuickCommandParameters { TransactionId = 7 });
        var withoutTx = Build(OcppAction.MeterValues, new QuickCommandParameters { TransactionId = 0 });

        Assert.Equal(7, withTx["transactionId"]!.GetValue<int>());
        Assert.Null(withoutTx["transactionId"]);
    }

    private static JsonArray Samples(JsonObject meterValues) =>
        meterValues["meterValue"]![0]!["sampledValue"]!.AsArray();

    [Fact]
    public void MeterValues_ReportsEveryMeasurandPerPhase()
    {
        var samples = Samples(Build(OcppAction.MeterValues, new QuickCommandParameters()));

        // 5 three-phase measurands + the phase-less offered current.
        Assert.Equal(16, samples.Count);
        foreach (var measurand in new[] { "Energy.Active.Import.Register", "Voltage", "Current.Import", "Temperature", "Power.Active.Import" })
        {
            var phases = samples.Where(s => s!["measurand"]!.GetValue<string>() == measurand)
                                .Select(s => s!["phase"]!.GetValue<string>()).ToList();
            Assert.Equal(new[] { "L1", "L2", "L3" }, phases);
        }

        var offered = samples.Single(s => s!["measurand"]!.GetValue<string>() == "Current.Offered");
        Assert.Null(offered!["phase"]);
        Assert.Equal("A", offered["unit"]!.GetValue<string>());
    }

    [Fact]
    public void MeterValues_SplitsTheMeterAcrossPhases_SoTheSumMatches()
    {
        var samples = Samples(Build(OcppAction.MeterValues, new QuickCommandParameters { MeterWh = 1000, PowerW = 11000 }));

        var energy = samples.Where(s => s!["measurand"]!.GetValue<string>() == "Energy.Active.Import.Register")
                            .Sum(s => int.Parse(s!["value"]!.GetValue<string>(), CultureInfo.InvariantCulture));
        var power = samples.Where(s => s!["measurand"]!.GetValue<string>() == "Power.Active.Import")
                           .Sum(s => int.Parse(s!["value"]!.GetValue<string>(), CultureInfo.InvariantCulture));

        Assert.Equal(1000, energy);
        Assert.Equal(11000, power);
    }

    [Fact]
    public void MeterValues_UsesInvariantDecimals_RegardlessOfCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("tr-TR"); // decimal comma
        try
        {
            var samples = Samples(Build(OcppAction.MeterValues, new QuickCommandParameters()));
            var voltage = samples.First(s => s!["measurand"]!.GetValue<string>() == "Voltage")!["value"]!.GetValue<string>();
            Assert.Contains(".", voltage);
            Assert.DoesNotContain(",", voltage);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void MeterValues_OmitsContextAndSoC_ByDefault()
    {
        var samples = Samples(Build(OcppAction.MeterValues, new QuickCommandParameters()));

        Assert.All(samples, s => Assert.Null(s!["context"]));
        Assert.DoesNotContain(samples, s => s!["measurand"]!.GetValue<string>() == "SoC");
    }

    [Fact]
    public void MeterValues_AddsContextAndSoC_WhenAsked()
    {
        var samples = Samples(Build(OcppAction.MeterValues, new QuickCommandParameters
        {
            MeterContext = ReadingContext.TransactionBegin, SoCPercent = 42,
        }));

        Assert.All(samples, s => Assert.Equal("Transaction.Begin", s!["context"]!.GetValue<string>()));
        var soc = samples.Single(s => s!["measurand"]!.GetValue<string>() == "SoC");
        Assert.Equal("42", soc!["value"]!.GetValue<string>());
        Assert.Equal("Percent", soc["unit"]!.GetValue<string>());
    }

    [Fact]
    public void IdTag_IsSharedByEveryCommandThatCarriesOne()
    {
        var p = new QuickCommandParameters { IdTag = "SESSION-TAG" };

        Assert.Equal("SESSION-TAG", Build(OcppAction.Authorize, p)["idTag"]!.GetValue<string>());
        Assert.Equal("SESSION-TAG", Build(OcppAction.StartTransaction, p)["idTag"]!.GetValue<string>());
        Assert.Equal("SESSION-TAG", Build(OcppAction.StopTransaction, p)["idTag"]!.GetValue<string>());
    }

    [Fact]
    public void TimestampOffset_ShiftsTheGeneratedTimestamp()
    {
        var node = Build(OcppAction.StartTransaction, new QuickCommandParameters { TimestampOffsetSeconds = -3600 });
        var sent = node["timestamp"]!.GetValue<DateTimeOffset>();

        Assert.InRange(sent.ToUniversalTime(),
            DateTimeOffset.UtcNow.AddSeconds(-3660), DateTimeOffset.UtcNow.AddSeconds(-3540));
    }

    [Fact]
    public void DropField_RemovesTheFirstRequiredField_ByDefault()
    {
        var node = Build(OcppAction.Authorize, new QuickCommandParameters { Distortion = Distortion.DropField });
        Assert.Null(node["idTag"]);
    }

    [Fact]
    public void DropField_RemovesTheNamedField()
    {
        var node = Build(OcppAction.StatusNotification, new QuickCommandParameters
        {
            Distortion = Distortion.DropField, DistortionField = "status",
        });

        Assert.Null(node["status"]);
        Assert.NotNull(node["connectorId"]);
    }

    [Fact]
    public void WrongTypes_SendsNumbersAsStrings()
    {
        var node = Build(OcppAction.StatusNotification, new QuickCommandParameters { Distortion = Distortion.WrongTypes });
        Assert.Equal("1", node["connectorId"]!.GetValue<string>());
    }

    [Fact]
    public void WrongTypes_SendsNumericStringsAsNumbers()
    {
        // MeterValues carries its readings as strings per spec; they come back out as numbers.
        var node = Build(OcppAction.MeterValues, new QuickCommandParameters { Distortion = Distortion.WrongTypes, MeterWh = 501 });
        var first = node["meterValue"]![0]!["sampledValue"]![0]!;

        Assert.Equal(167, first["value"]!.GetValue<double>()); // 501 Wh split over three phases
    }

    [Fact]
    public void UnknownField_AddsAnUnexpectedProperty()
    {
        var node = Build(OcppAction.Heartbeat, new QuickCommandParameters { Distortion = Distortion.UnknownField });
        Assert.NotNull(node[QuickCommandRunner.UnknownFieldName]);
    }

    [Fact]
    public void BadTimestamp_BreaksNestedTimestampsToo()
    {
        var node = Build(OcppAction.MeterValues, new QuickCommandParameters { Distortion = Distortion.BadTimestamp });
        var nested = node["meterValue"]![0]!["timestamp"]!.GetValue<string>();

        Assert.Equal(QuickCommandRunner.BrokenTimestamp, nested);
        Assert.False(DateTimeOffset.TryParse(nested, CultureInfo.InvariantCulture, out _));
    }

    [Fact]
    public void BadTimestamp_AddsOne_WhenTheMessageHasNone()
    {
        var node = Build(OcppAction.Heartbeat, new QuickCommandParameters { Distortion = Distortion.BadTimestamp });
        Assert.NotNull(node["timestamp"]);
    }

    [Fact]
    public void EmptyPayload_DropsEverything()
    {
        var node = Build(OcppAction.BootNotification, new QuickCommandParameters { Distortion = Distortion.EmptyPayload });
        Assert.Empty(node);
    }

    [Fact]
    public void NullValues_KeepsTheKeysButClearsTheValues()
    {
        var node = Build(OcppAction.StatusNotification, new QuickCommandParameters { Distortion = Distortion.NullValues });

        Assert.True(node.ContainsKey("status"));
        Assert.Null(node["status"]);
    }

    [Fact]
    public void Scenarios_OnlyReferenceKnownCommands()
    {
        foreach (var scenario in QuickScenarioCatalog.All)
        {
            Assert.NotEmpty(scenario.Steps);
            foreach (var step in scenario.Steps)
                Assert.NotNull(QuickCommandCatalog.ByAction(step.Action));
        }
    }

    [Fact]
    public void ScenarioSteps_AdjustACopy_LeavingTheUiParametersUntouched()
    {
        var p = new QuickCommandParameters { Status = ChargePointStatus.Available };
        var step = QuickScenarioCatalog.All.SelectMany(s => s.Steps).First(s => s.Adjust is not null);

        var copy = p.Copy();
        step.Adjust!(copy);

        Assert.Equal(ChargePointStatus.Available, p.Status);
    }
}
