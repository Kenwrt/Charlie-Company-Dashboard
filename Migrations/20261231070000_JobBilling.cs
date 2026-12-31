using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261231070000_JobBilling")]
public sealed class JobBilling : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE workforce_expenses ADD COLUMN bill integer REFERENCES "PayableInvoices"("Id") ON DELETE RESTRICT;
        CREATE INDEX expense_bill ON workforce_expenses(bill) WHERE bill IS NOT NULL;
        CREATE UNIQUE INDEX active_bill_job ON workforce_expenses(bill,job) WHERE voided_at IS NULL AND job IS NOT NULL;
        CREATE UNIQUE INDEX active_bill_work ON workforce_expenses(bill,work) WHERE voided_at IS NULL AND work IS NOT NULL;

        CREATE FUNCTION protect_allocated_bill() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE allocated numeric;
        BEGIN
            SELECT sum(amount) INTO allocated FROM workforce_expenses
                WHERE bill=OLD."Id" AND voided_at IS NULL;
            IF allocated IS NOT NULL AND (NEW."LocalOperationId"<>OLD."LocalOperationId"
                OR NEW."SupplyVendorId"<>OLD."SupplyVendorId" OR NEW."InvoiceNumber"<>OLD."InvoiceNumber"
                OR NEW."InvoiceDate"<>OLD."InvoiceDate" OR NEW."Status"='Void'
                OR NEW."OriginalAmount"<allocated) THEN
                RAISE EXCEPTION 'Correct job allocations first' USING ERRCODE='23514';
            END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER preserve_bill BEFORE UPDATE ON "PayableInvoices"
            FOR EACH ROW EXECUTE FUNCTION protect_allocated_bill();

        CREATE TABLE billing_invoices (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            request_id uuid UNIQUE NOT NULL,
            op integer NOT NULL, customer bigint NOT NULL, work bigint NOT NULL,
            FOREIGN KEY(op,customer,work) REFERENCES centcom_jobs(op,customer,id),
            description varchar(200) NOT NULL, amount numeric(16,2) NOT NULL CHECK(amount>0),
            due date NOT NULL, contract numeric(16,2) NOT NULL,
            created_by text NOT NULL, created timestamptz NOT NULL DEFAULT now(),
            object_key text UNIQUE NOT NULL, digest text, bytes bigint,
            issued date, issued_by text, issued_at timestamptz,
            delivered date, method text, delivered_by text, delivered_at timestamptz,
            voided_by text, voided_at timestamptz, reason varchar(240),
            CHECK(num_nonnulls(issued,issued_by,issued_at,digest,bytes) IN (0,5) AND issued<=due),
            CHECK(num_nonnulls(delivered,method,delivered_by,delivered_at) IN (0,4)
                AND (delivered IS NULL OR (issued IS NOT NULL AND delivered>=issued))),
            CHECK(num_nonnulls(voided_by,voided_at,reason) IN (0,3))
        );
        CREATE INDEX billing_work ON billing_invoices(op,work);
        CREATE TABLE billing_receipts (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            invoice bigint NOT NULL REFERENCES billing_invoices(id),
            received date NOT NULL, reference varchar(100) NOT NULL,
            amount numeric(16,2) NOT NULL CHECK(amount>0),
            actor text NOT NULL, created timestamptz NOT NULL DEFAULT now(),
            voided_by text, voided_at timestamptz, reason varchar(240),
            CHECK(num_nonnulls(voided_by,voided_at,reason) IN (0,3))
        );
        CREATE UNIQUE INDEX receipt_ref ON billing_receipts(invoice,lower(reference)) WHERE voided_at IS NULL;
        CREATE TABLE billing_downloads (
            invoice bigint NOT NULL REFERENCES billing_invoices(id),
            actor text NOT NULL, created timestamptz NOT NULL DEFAULT now()
        );
        CREATE TRIGGER retain_downloads BEFORE UPDATE OR DELETE ON billing_downloads
            FOR EACH ROW EXECUTE FUNCTION workforce_retain();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Retain billing history. Use a forward migration.");
}
