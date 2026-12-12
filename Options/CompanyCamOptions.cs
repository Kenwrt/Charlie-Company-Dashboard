namespace CharleyCompany.Dashboard.Web.Options;

public sealed class CompanyCamOptions
{
    public bool Enabled { get; set; }
    public string ApplicationKey { get; set; } = "";
    public string[] ChecklistTemplateIds { get; set; } = [];
}
