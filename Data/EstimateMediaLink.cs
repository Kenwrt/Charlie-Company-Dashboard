namespace CharleyCompany.Dashboard.Web.Data;

public sealed class EstimateMediaLink
{
    public int Id { get; set; }
    public int LocalOperationId { get; set; }
    public int QuoteId { get; set; }
    public string CompanyId { get; set; } = "";
    public string EstimateId { get; set; } = "";
    public string? ProjectId { get; set; }
    public string? OptionId { get; set; }
    public string State { get; set; } = "Pending";
    public string? Issue { get; set; }
    public ICollection<EstimateMediaItem> Media { get; set; } = [];
}

public sealed class EstimateMediaItem
{
    public int Id { get; set; }
    public int LinkId { get; set; }
    public EstimateMediaLink Link { get; set; } = null!;
    public string SourceId { get; set; } = "";
    public string Kind { get; set; } = "";
    public DateTimeOffset CapturedAt { get; set; }
    public string? TargetOptionId { get; set; }
    public string? Filename { get; set; }
    public DateTimeOffset? RemovedAt { get; set; }
    public string? AttachmentId { get; set; }
    public string State { get; set; } = "Pending";
}
