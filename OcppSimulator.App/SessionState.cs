namespace OcppSimulator.App;

/// <summary>Oturum durumu: transaction, meter, vs.</summary>
public sealed class SessionState
{
    public int TransactionId { get; set; }
    public bool IsCharging { get; set; }
    public int ConnectorId { get; set; } = 1;
    public string IdTag { get; set; } = "27759C52";
    public int MeterWh { get; set; }
    public double PowerW { get; set; } = 11000;
    public int MeterIncrementWh { get; set; } = 1000;
}
