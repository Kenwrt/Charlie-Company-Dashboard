using System.ComponentModel.DataAnnotations;

namespace CharleyCompany.Dashboard.Web.Data;

public sealed class OperationsReportEntry
{
    public Guid Id { get; set; }
    public int LocalOperationId { get; set; }
    [MaxLength(450)] public string PayeeId { get; set; } = "";
    [MaxLength(450)] public string ActorId { get; set; } = "";
    [MaxLength(20)] public string Kind { get; set; } = "";
    public DateOnly Period { get; set; }
    public int Revision { get; set; }
    [MaxLength(220)] public string? UniqueReference { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public string Details { get; set; } = "";
}
