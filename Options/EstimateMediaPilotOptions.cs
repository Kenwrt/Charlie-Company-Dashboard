namespace CharleyCompany.Dashboard.Web.Options;

public sealed class EstimateMediaPilotOptions
{
    public bool Enabled { get; set; }
    public DateTimeOffset? StartAfterUtc { get; set; }
    public string? SharedCompanyCamAccountId { get; set; }
    public bool DiscoverConversions { get; set; }
    public DateTimeOffset? ConversionProgressAfterUtc { get; set; }
    public ConvertedEstimateMediaOptions? ConvertedEstimate { get; set; }
}

public sealed class ConvertedEstimateMediaOptions
{
    public string CompanyId { get; set; } = "";
    public string EstimateId { get; set; } = "";
    public string JobId { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public DateTimeOffset? ProgressAfterUtc { get; set; }
}
