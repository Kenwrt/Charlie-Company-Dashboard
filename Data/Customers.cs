namespace CharleyCompany.Dashboard.Web.Data;

public sealed class Customer
{
    public long Id { get; set; }
    public int LocalOperationId { get; set; }
    public string? HousecallProCustomerId { get; set; }
    public string? DisplayName { get; set; }
    public bool NeedsReview { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public ICollection<CustomerContact> Contacts { get; } = [];
    public ICollection<CustomerProperty> Properties { get; } = [];
    public ICollection<QuoteCase> Quotes { get; } = [];
    public ICollection<HousecallProEstimate> Estimates { get; } = [];
    public ICollection<HousecallProJob> Jobs { get; } = [];
}

public sealed class CustomerContact
{
    public long Id { get; set; }
    public int LocalOperationId { get; set; }
    public long CustomerId { get; set; }
    public required string Kind { get; set; }
    public required string Value { get; set; }
    public string? Label { get; set; }
}

public sealed class CustomerProperty
{
    public long Id { get; set; }
    public int LocalOperationId { get; set; }
    public long CustomerId { get; set; }
    public required string Address { get; set; }
    public string? Label { get; set; }
}

public sealed class CustomerEstimateJob
{
    public int LocalOperationId { get; set; }
    public long CustomerId { get; set; }
    public int EstimateId { get; set; }
    public int JobId { get; set; }
}
