using System.ComponentModel.DataAnnotations;

namespace CharleyCompany.Dashboard.Web.Data;

public sealed class CompanyCamAccount
{
    [MaxLength(160)] public string Id { get; set; } = "";
    [MaxLength(200)] public string Name { get; set; } = "";
    public string ProtectedKey { get; set; } = "";
}
