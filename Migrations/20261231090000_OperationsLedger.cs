using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261231090000_OperationsLedger")]
public sealed class OperationsLedger : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql("""
        CREATE TABLE workforce_engagements (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            op integer NOT NULL, worker bigint NOT NULL,
            FOREIGN KEY(op,worker) REFERENCES workforce_people(op,id),
            account text REFERENCES "AspNetUsers"("Id") ON DELETE SET NULL,
            title varchar(100) NOT NULL,
            basis text NOT NULL CHECK(basis IN ('Hourly','Salary','Per job','Other')),
            compensation text, payroll_ref text,
            actor text NOT NULL, recorded timestamptz NOT NULL DEFAULT now(),
            replaced timestamptz
        );
        CREATE UNIQUE INDEX worker_current ON workforce_engagements(worker) WHERE replaced IS NULL;
        CREATE UNIQUE INDEX account_current ON workforce_engagements(op,account) WHERE replaced IS NULL;
        CREATE TABLE ledger_reviews (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            op integer NOT NULL REFERENCES "LocalOperations"("Id"),
            start_day date NOT NULL, end_day date NOT NULL, actor text NOT NULL,
            recorded timestamptz NOT NULL DEFAULT now(), matched integer NOT NULL,
            exceptions jsonb NOT NULL, source_hash text NOT NULL, ledger_hash text NOT NULL
        );
        CREATE TRIGGER retain_reviews BEFORE UPDATE OR DELETE ON ledger_reviews
            FOR EACH ROW EXECUTE FUNCTION workforce_retain();

        -- Bill allocations are job detail only. A vendor cost enters the ledger once at the AP bill.
        CREATE VIEW operation_entries AS
            SELECT op,'Invoice'::text category,id,issued AS posted_day,amount,customer,'work'::text kind,work target,
                description label,due,amount-coalesce((SELECT sum(amount) FROM billing_receipts r
                    WHERE r.invoice=i.id AND r.voided_at IS NULL),0) balance,0::integer minutes
            FROM billing_invoices i WHERE issued IS NOT NULL AND voided_at IS NULL
            UNION ALL
            SELECT i.op,'Receipt',r.id,r.received,r.amount,i.customer,'work',i.work,'Invoice #'||i.id,NULL,NULL,0
            FROM billing_receipts r JOIN billing_invoices i ON i.id=r.invoice
            WHERE i.voided_at IS NULL AND r.voided_at IS NULL
            UNION ALL
            SELECT p."LocalOperationId",'Bill',p."Id",p."InvoiceDate",p."OriginalAmount",NULL,NULL,
                p."SupplyVendorId",v."Name",p."DueDate",p."OriginalAmount"-p."AmountPaid",0
            FROM "PayableInvoices" p JOIN "SupplyVendors" v ON v."Id"=p."SupplyVendorId" WHERE p."Status"<>'Void'
            UNION ALL
            SELECT c."LocalOperationId",'Credit',c."Id",c."CreditDate",c."OriginalAmount",NULL,NULL,
                c."SupplyVendorId",v."Name",NULL,c."AvailableAmount",0
            FROM "VendorCredits" c JOIN "SupplyVendors" v ON v."Id"=c."SupplyVendorId"
            UNION ALL
            SELECT op,CASE WHEN bill IS NULL THEN 'Direct' ELSE 'Allocation' END,id,incurred,amount,customer,
                CASE WHEN work IS NULL THEN 'job' ELSE 'work' END,coalesce(work,job),category,NULL,NULL,0
            FROM workforce_expenses WHERE voided_at IS NULL
            UNION ALL
            SELECT a.op,CASE WHEN t.approved_at IS NULL THEN 'Pending' ELSE 'Labor' END,t.id,t.workday,
                coalesce(t.cost,0),a.customer,CASE WHEN a.work IS NULL THEN 'job' ELSE 'work' END,
                coalesce(a.work,a.job),p.display_name||' #'||p.id,NULL,NULL,coalesce(t.minutes,0)
            FROM workforce_time t JOIN workforce_assignments a ON a.id=t.assignment
            JOIN workforce_people p ON p.id=t.worker WHERE t.voided_at IS NULL AND t.attendance='Present'
            UNION ALL
            SELECT p."LocalOperationId",'Planned',s."Id",s."ExpectedDate",s."Amount",NULL,NULL,NULL,
                s."Category",NULL,NULL,0 FROM "FinanceScheduledCashUses" s JOIN "FinanceProfiles" p
                ON p."Id"=s."FinanceProfileId" WHERE s."IsActive";
        """);

    protected override void Down(MigrationBuilder migrationBuilder)=>
        throw new NotSupportedException("Preserve engagement and reconciliation history.");
}
