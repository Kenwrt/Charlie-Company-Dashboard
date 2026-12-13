using System.Security.Claims;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed class OperationsReportingService(
    AuthenticationStateProvider authentication,
    OperationAccessService operationAccess,
    IDbContextFactory<ApplicationDbContext> database,
    TimeProvider? timeProvider = null)
{
    public const string Roles = ApplicationRoles.Administrator + "," + ApplicationRoles.OperationsManager;
    public const string Weekly = "Friday report";
    public const string Receipt = "Receipt";
    public const string Reversal = "Reversal";
    public const string Issued = "Statement issued";
    public const string Approved = "Invoice approved";
    public const string Payment = "Payment recorded";
    public const string Cleared = "Payment cleared";
    public const string Voided = "Payment voided";
    public const string Review = "Line review";

    private const string PilotOperation = "nashville";
    private const string AgreementRules = "Version 3.0 §§5–6 and Exhibit B";
    private static readonly DateOnly EffectiveDate = new(2026, 12, 1);

    public async Task<ReportingAccess?> GetAccessAsync(int? operationId = null)
    {
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        var actor = user.FindFirstValue(ClaimTypes.NameIdentifier);
        var manager = user.IsInRole(ApplicationRoles.OperationsManager);
        var canApprove = user.IsInRole(ApplicationRoles.Administrator) && !manager;
        if (string.IsNullOrWhiteSpace(actor) || !(manager || canApprove))
            return null;

        var operation = (await operationAccess.GetAccessibleOperationsAsync(user))
            .SingleOrDefault(item => operationId.HasValue ? item.Id == operationId.Value
                : item.Slug.Equals(PilotOperation, StringComparison.OrdinalIgnoreCase));
        return operation is null ? null : new ReportingAccess(operation, actor, canApprove);
    }

    public async Task<IReadOnlyList<LocalOperation>> GetWeeklyOperationsAsync()
    {
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        if (!(user.IsInRole(ApplicationRoles.Administrator) || user.IsInRole(ApplicationRoles.OperationsManager)))
            return [];
        return await operationAccess.GetAccessibleOperationsAsync(user);
    }

    public async Task<IReadOnlyList<ReportingPayee>> GetPayeesAsync(int? operationId = null)
    {
        var access = await RequireAccessAsync(operationId);
        if (!access.CanApprove)
            return [new ReportingPayee(access.ActorId, "My records")];

        await using var db = await database.CreateDbContextAsync();
        var activeManagers = db.UserRoles.Where(link => db.Roles.Any(role =>
            role.Id == link.RoleId && role.Name == ApplicationRoles.OperationsManager)).Select(link => link.UserId);
        var assignedManagers = db.UserLocalOperations
            .Where(link => link.LocalOperationId == access.Operation.Id && activeManagers.Contains(link.UserId))
            .Select(link => link.UserId);
        var previousPayees = db.Set<OperationsReportEntry>()
            .Where(row => row.LocalOperationId == access.Operation.Id).Select(row => row.PayeeId);

        var users = await db.Users.Where(user => assignedManagers.Contains(user.Id) || previousPayees.Contains(user.Id))
            .OrderBy(user => user.UserName).Select(user => new ReportingPayee(user.Id, user.UserName ?? user.Id)).ToListAsync();
        var missing = (await previousPayees.Distinct().ToListAsync()).Except(users.Select(user => user.Id));
        users.AddRange(missing.Select(id => new ReportingPayee(id, $"Former account ({id})")));
        return users;
    }

    public async Task<IReadOnlyList<OperationsReportEntry>> ReadAsync(string payee, DateOnly period, int? weeklyOperationId = null)
    {
        var access = await RequireAccessAsync(weeklyOperationId);
        await using var db = await database.CreateDbContextAsync();
        await EnsurePayeeAsync(db, access, payee);
        var rows = await Stream(db, access, payee, period).AsNoTracking().OrderBy(row => row.Revision).ToListAsync();
        if (weeklyOperationId.HasValue)
            return rows.Where(row => row.Kind == Weekly).ToList();
        if (access.CanApprove)
            return rows;

        var issued = rows.Where(row => row.Kind == Issued).SelectMany(row => ReadDetails<StatementIssue>(row).LineIds).ToHashSet();
        return rows.Where(row => row.Kind switch
        {
            Weekly or Issued or Approved => true,
            Receipt or Reversal => issued.Contains(row.Id),
            Review => issued.Contains(ReadDetails<LineReview>(row).LineId),
            _ => false
        }).ToList();
    }

    public async Task SubmitWeeklyAsync(DateOnly friday, FridayReport report, int expectedRevision, int? operationId = null)
    {
        var access = await RequireAccessAsync(operationId);
        Require(!access.CanApprove, "An assigned Operations Manager submits their own report.");
        Require(friday.DayOfWeek == DayOfWeek.Friday && friday <= Today(access).AddDays(7),
            "Enter a Friday for the reporting week.");
        Require(report.CompanyCamEvidence is null || (report.CompanyCamEvidence.Friday == friday &&
                (report.CompanyCamEvidence.LocalOperationId == access.Operation.Id ||
                 report.CompanyCamEvidence.LocalOperationId is null && access.Operation.Slug == PilotOperation)),
            "CompanyCam evidence must be read for this reporting week.");
        Require(report.Metrics.Length == FridayReport.Definitions.Length &&
            report.Metrics.All(metric => (metric.Actual is >= 0 and <= 100000000 || metric.Actual is null && ValidText(metric.Notes, 500)) &&
                ValidText(metric.Target, 160) && (metric.Notes?.Length ?? 0) <= 500),
            "Enter a nonnegative actual and a target for each measure. Use the notes to explain any unavailable figure.");
        Require(ValidText(report.NextActions, 4000) && ValidText(report.SourceReferences, 2000)
            && (report.ExpiringEstimates?.Length ?? 0) <= 4000 && (report.OperationsNotes?.Length ?? 0) <= 4000,
            "Enter next actions and source references within the field limits.");
        await using var db = await database.CreateDbContextAsync();
        var rows = await Stream(db, access, access.ActorId, friday).AsNoTracking().OrderBy(row => row.Revision).ToListAsync();
        var comparable = operationId.HasValue ? rows.LastOrDefault(row => row.Kind == Weekly) : rows.LastOrDefault();
        Require((comparable?.Revision ?? 0) == expectedRevision, "This report changed. Reload before submitting again.");
        await AppendAsync(db, access, access.ActorId, friday, rows, Weekly, report);
    }

    public async Task AddReceiptAsync(string payee, DateOnly month, ReceiptInput input, int expectedRevision)
    {
        var access = await RequireAccountingAsync(month);
        await using var db = await database.CreateDbContextAsync();
        var rows = await LoadForWriteAsync(db, access, payee, month, expectedRevision);
        Require(ValidText(input.Reference, 180) && ValidText(input.JobNumber, 100)
            && ValidText(input.Evidence, 3000) && ValidText(input.AgreementReference, 220),
            "Enter the receipt allocation ID, Housecall Pro job number, agreement reference, and reconciliation evidence.");
        var jobNumber = input.JobNumber.Trim();
        var matchingJobs = await db.HousecallProJobs.AsNoTracking()
            .Where(job => job.LocalOperationId == access.Operation.Id && job.JobNumber == jobNumber)
            .Select(job => job.ExternalId).Take(2).ToListAsync();
        Require(matchingJobs.Count == 1, "Use a job number that identifies one synced job in this operation.");
        Require(IsMoney(input.Cash) && IsMoney(input.Exclusions) && input.Cash > input.Exclusions
            && input.Exclusions >= 0 && input.Cash <= 100000000, "Enter valid receipt and exclusion amounts.");
        var baseRate = input.Tier switch { "A" => 0.12m, "B" => 0.035m, "C" => 0.08m, _ => 0m };
        Require(baseRate > 0m && input.MarginPercent is >= 0 and <= 100 && input.MarginFloor is >= 0 and <= 100
            && input.SplitPercent is > 0 and <= 100,
            "Enter a valid tier, margin, margin floor, and split percentage.");
        Require(input.SignedOn >= EffectiveDate && input.DepositOn >= input.SignedOn
            && input.DepositOn <= input.CollectedOn && input.CollectedOn <= input.EligibleOn
            && input.EligibleOn <= Today(access) && StartOfMonth(input.EligibleOn) == month,
            "Check the signed, deposit, collection and eligibility dates for this statement month.");
        Require(input.EndedOn is null || (input.SignedOn <= input.EndedOn.Value &&
            input.DepositOn <= input.EndedOn.Value && input.CollectedOn.DayNumber - input.EndedOn.Value.DayNumber <= 90),
            "The sale or receipt falls outside the post-engagement commission terms.");
        Require(input.SplitPercent == 100 || ValidText(input.SplitApproval, 500), "Record the written pre-close split approval.");
        Require((input.MarginApproval?.Length ?? 0) <= 500 && (input.SplitApproval?.Length ?? 0) <= 500
            && (input.MarginFloor == 40 || ValidText(input.MarginApproval, 500)),
            "Record the signed authority for a different margin floor and any written pre-signing exception.");

        var effectiveRate = input.MarginPercent < input.MarginFloor && !input.HasMarginException ? baseRate / 2m : baseRate;
        Require(!input.HasMarginException || ValidText(input.MarginApproval, 500), "Record the written pre-signing margin exception.");
        var eligibleCash = input.Cash - input.Exclusions;
        var amount = Round(eligibleCash * effectiveRate * input.SplitPercent / 100m);
        Require(amount > 0, "The calculated commission rounds to zero.");
        var line = new CommissionLine(input.Reference.Trim(), jobNumber, matchingJobs[0], input.CollectedOn, input.Tier,
            input.Cash, input.Exclusions, effectiveRate, input.SplitPercent, amount, null, input.Evidence.Trim(),
            AgreementRules, input);
        await AppendAsync(db, access, payee, month, rows, Receipt, line, ReferenceKey(Receipt, input.Reference));
    }

    public async Task AddReversalAsync(string payee, DateOnly month, Guid originalId, string reference,
        DateOnly eventDate, decimal excludedCash, string reason, int expectedRevision)
    {
        var access = await RequireAccountingAsync(month);
        await using var db = await database.CreateDbContextAsync();
        var rows = await LoadForWriteAsync(db, access, payee, month, expectedRevision);
        Require(ValidText(reference, 180) && ValidText(reason, 3000) && IsMoney(excludedCash) && excludedCash > 0,
            "Enter an adjustment ID, affected commissionable cash, and written reason.");
        var original = await db.Set<OperationsReportEntry>().AsNoTracking().SingleOrDefaultAsync(row =>
            row.Id == originalId && row.LocalOperationId == access.Operation.Id && row.PayeeId == payee && row.Kind == Receipt);
        Require(original is not null, "Select an original commission receipt for this operation and payee.");
        var source = ReadDetails<CommissionLine>(original!);
        Require(original!.Period <= month && eventDate >= source.EventDate && eventDate <= Today(access) &&
            StartOfMonth(eventDate) <= month && eventDate.DayNumber - source.EventDate.DayNumber <= 90,
            "The adjustment event must fall within 90 days of the original collection.");

        // Serialize reversals of the same receipt even if they are entered against different months.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var priorRows = await db.Set<OperationsReportEntry>().AsNoTracking().Where(row =>
            row.LocalOperationId == access.Operation.Id && row.PayeeId == payee && row.Kind == Reversal).ToListAsync();
        var prior = priorRows.Select(ReadDetails<CommissionLine>).Where(line => line.OriginalId == originalId).ToArray();
        var reversedCash = prior.Sum(line => -line.Cash) + excludedCash;
        Require(reversedCash <= source.Cash - source.Exclusions, "The adjustment exceeds the original eligible cash.");
        var amount = Round(reversedCash * source.Rate * source.SplitPercent / 100m) - prior.Sum(line => -line.Amount);
        var line = source with { Reference = reference.Trim(), EventDate = eventDate, Cash = -excludedCash, Exclusions = 0,
            Amount = -amount, OriginalId = originalId, Evidence = reason.Trim(), ReceiptEvidence = null };
        await AppendAsync(db, access, payee, month, rows, Reversal, line, ReferenceKey(Reversal, reference), transaction);
    }

    public async Task ReviewLineAsync(string payee, DateOnly month, Guid line, bool hold, string reason, int revision)
    {
        var access = await RequireAccountingAsync(month);
        await using var db = await database.CreateDbContextAsync();
        var rows = await LoadForWriteAsync(db, access, payee, month, revision);
        Require(ValidText(reason, 2000) && AvailableLines(rows).Any(row => row.Id == line),
            "Select an unapproved line and enter the written decision or dispute reason.");
        await AppendAsync(db, access, payee, month, rows, Review, new LineReview(line, hold, reason.Trim()));
    }

    public async Task IssueAsync(string payee, DateOnly month, string note, int revision)
    {
        var access = await RequireAccountingAsync(month);
        await using var db = await database.CreateDbContextAsync();
        var rows = await LoadForWriteAsync(db, access, payee, month, revision);
        Require(month.AddMonths(1) <= Today(access) && ValidText(note, 2000),
            "Issue statements after month-end and record the delivery or revision note.");
        var available = AvailableLines(rows).ToArray();
        var statement = new StatementIssue(available.Select(row => row.Id).ToArray(),
            available.Where(row => IsHeld(rows, row.Id)).Select(row => row.Id).ToArray(),
            available.Where(row => !IsHeld(rows, row.Id)).Sum(row => ReadDetails<CommissionLine>(row).Amount), note.Trim());
        await AppendAsync(db, access, payee, month, rows, Issued, statement);
    }

    public async Task ApproveAsync(string payee, DateOnly month, string invoice, DateOnly received, Guid[] selected,
        string evidence, int revision)
    {
        var access = await RequireAccountingAsync(month);
        await using var db = await database.CreateDbContextAsync();
        var rows = await LoadForWriteAsync(db, access, payee, month, revision);
        var issue = rows.LastOrDefault(row => row.Kind == Issued);
        var ids = selected.Distinct().ToArray();
        Require(issue is not null && ids.Length > 0 && ValidText(invoice, 180) && ValidText(evidence, 2000)
            && received >= month.AddMonths(1) && received <= Today(access),
            "Issue the statement and provide the complete invoice reference, received date and approval evidence.");
        var issued = ReadDetails<StatementIssue>(issue!);
        var eligible = AvailableLines(rows).Where(row => !IsHeld(rows, row.Id) && issued.LineIds.Contains(row.Id)).ToArray();
        var included = eligible.Where(row => ids.Contains(row.Id)).ToArray();
        Require(included.Length == ids.Length, "Select only issued, undisputed, unapproved lines.");
        Require(AvailableLines(rows).Where(row => row.Kind == Reversal && !IsHeld(rows, row.Id)).All(row => ids.Contains(row.Id)),
            "Issue and include all undisputed reversals for this month in the invoice approval.");
        var amount = included.Sum(row => ReadDetails<CommissionLine>(row).Amount);
        Require(amount >= 0, "Net reversals exceed the available commission. Hold approval until finance can reconcile the balance.");
        var approval = new InvoiceApproval(issue!.Id, invoice.Trim(), received, received.AddDays(14), ids, amount, evidence.Trim());
        await AppendAsync(db, access, payee, month, rows, Approved, approval, ReferenceKey("Invoice", payee + ":" + invoice));
    }

    public async Task RecordPaymentAsync(string payee, DateOnly month, Guid invoiceId, string reference, DateOnly paidOn,
        decimal paidAmount, string evidence, int revision)
    {
        var access = await RequireAccountingAsync(month);
        await using var db = await database.CreateDbContextAsync();
        var rows = await LoadForWriteAsync(db, access, payee, month, revision);
        var approval = rows.SingleOrDefault(row => row.Id == invoiceId && row.Kind == Approved);
        Require(approval is not null && ValidText(reference, 180) && ValidText(evidence, 2000),
            "Select an approved invoice and enter the accounting payment reference and evidence.");
        var invoice = ReadDetails<InvoiceApproval>(approval!);
        var recorded = ActivePayments(rows).Select(ReadDetails<PaymentRecord>)
            .Where(payment => payment.InvoiceId == invoiceId).Sum(payment => payment.Amount);
        Require(paidOn >= invoice.Received && paidOn <= Today(access) && IsMoney(paidAmount)
            && paidAmount > 0 && paidAmount <= invoice.Amount - recorded,
            "Enter a payment date and an amount within the approved invoice balance.");
        await AppendAsync(db, access, payee, month, rows, Payment,
            new PaymentRecord(invoiceId, reference.Trim(), paidOn, paidAmount, evidence.Trim()), ReferenceKey(Payment, reference));
    }

    public async Task RecordClearingAsync(string payee, DateOnly month, Guid paymentId, string reference, DateOnly date, int revision)
    {
        var access = await RequireAccountingAsync(month);
        await using var db = await database.CreateDbContextAsync();
        var rows = await LoadForWriteAsync(db, access, payee, month, revision);
        var payment = ActivePayments(rows).SingleOrDefault(row => row.Id == paymentId);
        Require(payment is not null && ValidText(reference, 180) && date >= ReadDetails<PaymentRecord>(payment!).PaidOn &&
            date <= Today(access) && !rows.Any(row => row.Kind == Cleared && ReadDetails<ClearingRecord>(row).PaymentId == paymentId),
            "Select an uncleared payment and enter a valid clearing date and reconciliation reference.");
        await AppendAsync(db, access, payee, month, rows, Cleared, new ClearingRecord(paymentId, date, reference.Trim()));
    }

    public async Task VoidPaymentAsync(string payee, DateOnly month, Guid paymentId, string evidence, int revision)
    {
        var access = await RequireAccountingAsync(month);
        await using var db = await database.CreateDbContextAsync();
        var rows = await LoadForWriteAsync(db, access, payee, month, revision);
        Require(ValidText(evidence, 2000) && ActivePayments(rows).Any(row => row.Id == paymentId)
            && !rows.Any(row => row.Kind == Cleared && ReadDetails<ClearingRecord>(row).PaymentId == paymentId),
            "Select an uncleared payment and record the accounting correction or void reference.");
        await AppendAsync(db, access, payee, month, rows, Voided, new PaymentVoid(paymentId, evidence.Trim()));
    }

    public static IEnumerable<OperationsReportEntry> ActivePayments(IReadOnlyList<OperationsReportEntry> rows)
    {
        var voided = rows.Where(row => row.Kind == Voided).Select(row => ReadDetails<PaymentVoid>(row).PaymentId).ToHashSet();
        return rows.Where(row => row.Kind == Payment && !voided.Contains(row.Id));
    }

    public static T ReadDetails<T>(OperationsReportEntry row) => JsonSerializer.Deserialize<T>(row.Details)!;

    public static IEnumerable<OperationsReportEntry> AvailableLines(IReadOnlyList<OperationsReportEntry> rows)
    {
        var approved = rows.Where(row => row.Kind == Approved)
            .SelectMany(row => ReadDetails<InvoiceApproval>(row).LineIds).ToHashSet();
        return rows.Where(row => (row.Kind is Receipt or Reversal) && !approved.Contains(row.Id));
    }

    public static bool IsHeld(IReadOnlyList<OperationsReportEntry> rows, Guid id) =>
        rows.Where(row => row.Kind == Review).Select(ReadDetails<LineReview>).LastOrDefault(review => review.LineId == id)?.Held == true;

    private async Task<ReportingAccess> RequireAccessAsync(int? operationId = null) =>
        await GetAccessAsync(operationId) ?? throw new ReportingException("You do not have access to reporting for this local operation.");

    private async Task<ReportingAccess> RequireAccountingAsync(DateOnly month)
    {
        var access = await RequireAccessAsync();
        Require(access.CanApprove, "Only a dashboard administrator can perform this action.");
        Require(month.Day == 1 && month >= EffectiveDate && month <= Today(access), "Select a valid statement month.");
        return access;
    }

    private static async Task EnsurePayeeAsync(ApplicationDbContext db, ReportingAccess access, string payee)
    {
        if (!access.CanApprove)
        {
            Require(access.ActorId == payee, "You can view only your own reports and statements.");
            return;
        }

        Require(ValidText(payee, 450) && (await db.UserLocalOperations.AnyAsync(link =>
            link.LocalOperationId == access.Operation.Id && link.UserId == payee
            && db.UserRoles.Any(roleLink => roleLink.UserId == payee && db.Roles.Any(role =>
                role.Id == roleLink.RoleId && role.Name == ApplicationRoles.OperationsManager)))
            || await db.Set<OperationsReportEntry>().AnyAsync(row =>
                row.LocalOperationId == access.Operation.Id && row.PayeeId == payee)),
            "Select an assigned Operations Manager or a payee with existing Nashville records.");
    }

    private static IQueryable<OperationsReportEntry> Stream(ApplicationDbContext db, ReportingAccess access, string payee, DateOnly period) =>
        db.Set<OperationsReportEntry>().Where(row =>
            row.LocalOperationId == access.Operation.Id && row.PayeeId == payee && row.Period == period);

    private static async Task<List<OperationsReportEntry>> LoadForWriteAsync(ApplicationDbContext db, ReportingAccess access,
        string payee, DateOnly period, int revision)
    {
        await EnsurePayeeAsync(db, access, payee);
        var rows = await Stream(db, access, payee, period).AsNoTracking().OrderBy(row => row.Revision).ToListAsync();
        Require((rows.LastOrDefault()?.Revision ?? 0) == revision, "This record changed. Reload before adding another entry.");
        return rows;
    }

    private async Task AppendAsync<T>(ApplicationDbContext db, ReportingAccess access, string payee, DateOnly period,
        List<OperationsReportEntry> rows, string kind, T details, string? uniqueReference = null,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null)
    {
        db.Add(new OperationsReportEntry
        {
            Id = Guid.NewGuid(), LocalOperationId = access.Operation.Id, PayeeId = payee, ActorId = access.ActorId,
            Period = period, Revision = (rows.LastOrDefault()?.Revision ?? 0) + 1, RecordedAt = Clock.GetUtcNow(),
            Kind = kind, Details = JsonSerializer.Serialize(details), UniqueReference = uniqueReference
        });
        try
        {
            await db.SaveChangesAsync();
            if (transaction is not null)
                await transaction.CommitAsync();
        }
        catch (Exception exception) when ((exception as PostgresException ?? exception.InnerException as PostgresException)
            is { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.SerializationFailure })
        {
            throw new ReportingException("The reference already exists or the record changed concurrently. Reload before retrying.");
        }
    }

    private static bool ValidText(string? value, int limit) => !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= limit;
    private static bool IsMoney(decimal value) => decimal.Round(value, 2) == value;
    private static decimal Round(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    private static DateOnly StartOfMonth(DateOnly date) => new(date.Year, date.Month, 1);
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;
    private DateOnly Today(ReportingAccess access) => DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTimeBySystemTimeZoneId(Clock.GetUtcNow(), access.Operation.TimeZone).DateTime);
    private static string ReferenceKey(string kind, string reference) => kind + ":" +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(reference.Trim().ToUpperInvariant())));
    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ReportingException(message);
    }
}

public sealed record ReportingAccess(LocalOperation Operation, string ActorId, bool CanApprove);
public sealed record ReportingPayee(string Id, string Name);
public sealed class ReportingException(string message) : Exception(message) { }

public sealed class FridayReport
{
    public static readonly (string Label, string Target)[] Definitions =
    [
        ("Old-estimate and past-client touches", "75"), ("Live conversations", "25"),
        ("Appointments set", "3"), ("Estimates presented", "5"),
        ("New partner contacts", "5"), ("Partner meetings held", "2"),
        ("Active-job visits with an upsell presented (%)", "100%"),
        ("Housecall Pro and CompanyCam completeness (%)", "95%"),
        ("Speed-to-lead (business minutes)", "60 minutes"),
        ("Appointment rate (%)", "Track weekly"),
        ("Estimate close rate by count (%)", "10% Dec, 12% Jan, 15% by Mar"),
        ("Estimate close rate by dollars (%)", "Track weekly"),
        ("Average job size ($)", "Track weekly"), ("Upsell attach rate (%)", "Track weekly"),
        ("Cash collected this week on jobs worked ($)", "Track weekly"),
        ("Cash due next week on jobs worked ($)", "Track weekly")
    ];

    public FridayMetric[] Metrics { get; set; } = Definitions.Select(row => new FridayMetric { Target = row.Target }).ToArray();
    public string NextActions { get; set; } = "";
    public string SourceReferences { get; set; } = "";
    public string ExpiringEstimates { get; set; } = "";
    public string OperationsNotes { get; set; } = "";
    public CompanyCamFridaySnapshot? CompanyCamEvidence { get; set; }
}

public sealed class FridayMetric
{
    public decimal? Actual { get; set; }
    public string Target { get; set; } = "";
    public string Notes { get; set; } = "";
}

public sealed class ReceiptInput
{
    public string Reference { get; set; } = "";
    public string JobNumber { get; set; } = "";
    public string Tier { get; set; } = "";
    public decimal Cash { get; set; }
    public decimal Exclusions { get; set; }
    public decimal MarginPercent { get; set; }
    public decimal MarginFloor { get; set; } = 40;
    public bool HasMarginException { get; set; }
    public string MarginApproval { get; set; } = "";
    public decimal SplitPercent { get; set; } = 100;
    public string SplitApproval { get; set; } = "";
    public DateOnly SignedOn { get; set; }
    public DateOnly DepositOn { get; set; }
    public DateOnly CollectedOn { get; set; }
    public DateOnly EligibleOn { get; set; }
    public DateOnly? EndedOn { get; set; }
    public string AgreementReference { get; set; } = "";
    public string Evidence { get; set; } = "";
}

public sealed record CommissionLine(string Reference, string JobNumber, string JobId, DateOnly EventDate, string Tier,
    decimal Cash, decimal Exclusions, decimal Rate, decimal SplitPercent, decimal Amount, Guid? OriginalId,
    string Evidence, string Rules, ReceiptInput? ReceiptEvidence);
public sealed record StatementIssue(Guid[] LineIds, Guid[] HeldLineIds, decimal UndisputedTotal, string Note);
public sealed record LineReview(Guid LineId, bool Held, string Reason);
public sealed record InvoiceApproval(Guid StatementId, string Invoice, DateOnly Received, DateOnly Due, Guid[] LineIds,
    decimal Amount, string Evidence);
public sealed record PaymentRecord(Guid InvoiceId, string Reference, DateOnly PaidOn, decimal Amount, string Evidence);
public sealed record ClearingRecord(Guid PaymentId, DateOnly Date, string Reference);
public sealed record PaymentVoid(Guid PaymentId, string Evidence);
