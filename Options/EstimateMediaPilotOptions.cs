namespace CharleyCompany.Dashboard.Web.Options;

public sealed class EstimateMediaPilotOptions
{
    public bool Enabled { get; set; }
    public DateTimeOffset? StartAfterUtc { get; set; }
    public string? SharedCompanyCamAccountId { get; set; }
}
