using System.Security.Claims;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static CharleyCompany.Dashboard.Web.Services.OperationsReportingService;

namespace CharleyCompany.Dashboard.Tests;

public sealed class OperationsReportingTests
{
    private static readonly DateOnly Month = new(2026, 12, 1);
    private static readonly DateOnly Friday = new(2026, 12, 11);

    [ReportingPostgresFact]
    public async Task AssignedManagerAndAdministratorCompleteAuditableCommissionWorkflow()
    {
        var baseConnection = Environment.GetEnvironmentVariable("CCD_REPORTING_TEST_POSTGRES");
        var scratch = new NpgsqlConnectionStringBuilder(baseConnection) { Database = "ccd_reporting_" + Guid.NewGuid().ToString("N") };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<ApplicationDbContext>(options => options.UseNpgsql(scratch.ConnectionString));
        services.AddIdentityCore<ApplicationUser>(options => options.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
            .AddRoles<IdentityRole>().AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
        await using var fixture = factory.CreateDbContext();
        try
        {
            await fixture.Database.MigrateAsync();
            Assert.Contains("20261211220000_AddOperationsReporting", await fixture.Database.GetAppliedMigrationsAsync());

            var nashville = new LocalOperation { Slug = "nashville", Name = "Nashville" };
            var knoxville = new LocalOperation { Slug = "knoxville", Name = "Knoxville" };
            fixture.AddRange(nashville, knoxville);
            fixture.AddRange(new ApplicationUser { Id = "manager", UserName = "Manager" },
                new ApplicationUser { Id = "other", UserName = "Other" },
                new ApplicationUser { Id = "outside", UserName = "Outside" });
            fixture.Roles.Add(new IdentityRole { Id = "om", Name = ApplicationRoles.OperationsManager });
            foreach (var id in new[] { "manager", "other", "outside" })
                fixture.UserRoles.Add(new IdentityUserRole<string> { RoleId = "om", UserId = id });
            await fixture.SaveChangesAsync();

            fixture.UserLocalOperations.AddRange(
                new UserLocalOperation { LocalOperationId = nashville.Id, UserId = "manager" },
                new UserLocalOperation { LocalOperationId = nashville.Id, UserId = "other" },
                new UserLocalOperation { LocalOperationId = knoxville.Id, UserId = "outside" });
            fixture.HousecallProJobs.AddRange(
                new HousecallProJob { LocalOperationId = nashville.Id, ExternalId = "job-1", JobNumber = "100" },
                new HousecallProJob { LocalOperationId = knoxville.Id, ExternalId = "job-2", JobNumber = "999" });
            await fixture.SaveChangesAsync();

            var manager = ForRole(factory, "manager", ApplicationRoles.OperationsManager);
            var outside = ForRole(factory, "outside", ApplicationRoles.OperationsManager);
            var admin = ForRole(factory, "admin", ApplicationRoles.Administrator);
            Assert.Equal(nashville.Id, (await manager.GetAccessAsync())!.Operation.Id);
            Assert.Null(await outside.GetAccessAsync());
            await Assert.ThrowsAsync<ReportingException>(() => manager.ReadAsync("other", Month));

            var weekly = new FridayReport { NextActions = "Schedule follow-ups", SourceReferences = "Synthetic activity log" };
            foreach (var metric in weekly.Metrics)
                metric.Actual = 1;
            await manager.SubmitWeeklyAsync(Friday, weekly, 0);
            await Assert.ThrowsAsync<ReportingException>(() => manager.SubmitWeeklyAsync(Friday, weekly, 0));
            Assert.Equal(Weekly, Assert.Single(await admin.ReadAsync("manager", Friday)).Kind);

            ReceiptInput ReceiptInput(string id, string job = "100") => new()
            {
                Reference = id, JobNumber = job, AgreementReference = "Synthetic agreement", Evidence = "Synthetic receipt",
                Tier = "A", Cash = 1000m, Exclusions = 100m, MarginPercent = 35m, SplitPercent = 50m,
                SplitApproval = "Synthetic pre-close written split", SignedOn = Friday,
                DepositOn = Friday, CollectedOn = Friday, EligibleOn = Friday
            };

            await Assert.ThrowsAsync<ReportingException>(() => manager.AddReceiptAsync("manager", Month, ReceiptInput("test-1"), 0));
            await Assert.ThrowsAsync<ReportingException>(() => admin.AddReceiptAsync("manager", Month, ReceiptInput("test-1", "999"), 0));
            await admin.AddReceiptAsync("manager", Month, ReceiptInput("test-1"), 0);
            await Assert.ThrowsAsync<ReportingException>(() => admin.AddReceiptAsync("other", Month, ReceiptInput("test-1"), 0));
            Assert.Empty(await manager.ReadAsync("manager", Month));

            var receipt = Assert.Single(await admin.ReadAsync("manager", Month));
            Assert.Equal(27m, ReadDetails<CommissionLine>(receipt).Amount);
            await admin.AddReversalAsync("manager", Month, receipt.Id, "refund-1", Friday.AddDays(1), 100m, "Refund", 1);
            await admin.AddReceiptAsync("manager", Month, ReceiptInput("test-2"), 2);
            var rows = await admin.ReadAsync("manager", Month);
            var reversal = Assert.Single(rows, row => row.Kind == Reversal);
            Assert.Equal(-3m, ReadDetails<CommissionLine>(reversal).Amount);
            var disputed = rows.Last();
            await admin.ReviewLineAsync("manager", Month, disputed.Id, true, "Attribution disputed", 3);
            await admin.IssueAsync("manager", Month, "Released in CCD", 4);

            var invoiceDate = new DateOnly(2027, 1, 5);
            await Assert.ThrowsAsync<ReportingException>(() =>
                manager.ApproveAsync("manager", Month, "INV", invoiceDate, [receipt.Id, reversal.Id], "Evidence", 5));
            await Assert.ThrowsAsync<ReportingException>(() =>
                admin.ApproveAsync("manager", Month, "INV", invoiceDate, [receipt.Id, disputed.Id], "Evidence", 5));
            await admin.ApproveAsync("manager", Month, "INV", invoiceDate, [receipt.Id, reversal.Id], "Evidence", 5);
            var invoice = (await admin.ReadAsync("manager", Month)).Last();
            Assert.Equal(24m, ReadDetails<InvoiceApproval>(invoice).Amount);
            await Assert.ThrowsAsync<ReportingException>(() =>
                admin.RecordPaymentAsync("manager", Month, invoice.Id, "wrong", invoiceDate, 25m, "Evidence", 6));
            await admin.RecordPaymentAsync("manager", Month, invoice.Id, "PAY-1", invoiceDate, 24m, "Accounting stub", 6);
            var payment = (await admin.ReadAsync("manager", Month)).Last();
            await admin.RecordClearingAsync("manager", Month, payment.Id, "RECON-1", invoiceDate, 7);

            var audit = await admin.ReadAsync("manager", Month);
            Assert.Equal(8, audit.Count);
            Assert.All(audit, row => Assert.Equal("admin", row.ActorId));
            Assert.Equal(payment.Id, ReadDetails<ClearingRecord>(audit.Last()).PaymentId);
            Assert.DoesNotContain(await manager.ReadAsync("manager", Month), row => row.Kind is Payment or Cleared);

            await fixture.UserLocalOperations.Where(link => link.UserId == "manager").ExecuteDeleteAsync();
            Assert.Null(await manager.GetAccessAsync());
            await Assert.ThrowsAsync<ReportingException>(() => manager.ReadAsync("manager", Month));
        }
        finally
        {
            await fixture.Database.EnsureDeletedAsync();
        }
    }

    private static OperationsReportingService ForRole(IDbContextFactory<ApplicationDbContext> factory, string user, string role)
    {
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user), new Claim(ClaimTypes.Role, role)], "test");
        var auth = new FixedAuthentication(new ClaimsPrincipal(identity));
        return new OperationsReportingService(auth, new OperationAccessService(auth, factory), factory, new ReportingClock());
    }

    private sealed class FixedAuthentication(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(principal));
    }

    private sealed class ReportingClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2027, 1, 10, 18, 0, 0, TimeSpan.Zero);
    }
}

public sealed class ReportingPostgresFactAttribute : FactAttribute
{
    public ReportingPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CCD_REPORTING_TEST_POSTGRES")))
            Skip = "Requires a disposable PostgreSQL server with permission to create scratch databases.";
    }
}
