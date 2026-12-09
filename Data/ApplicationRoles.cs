namespace CharleyCompany.Dashboard.Web.Data;

public static class ApplicationRoles
{
    public const string Administrator = "Administrator";
    public const string LocalOperator = "LocalOperator";

    public const string OperationsManager = "Operations Manager";
    public const string FinanceDashboardPolicy = "FinanceDashboard";
    public const string AssignedOperationRoles = LocalOperator + "," + OperationsManager;

    public const string HousecallProDashboardRoles = Administrator + "," + AssignedOperationRoles;

    public static readonly string[] All = [Administrator, LocalOperator, OperationsManager];

    public static bool UsesOperationAssignments(string role) =>
        role is LocalOperator or OperationsManager;
}
