using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261230210000_ContractChanges")]
public sealed class ContractChanges : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE centcom_jobs ADD UNIQUE(id,op,customer,quote,version,proposal);
        ALTER TABLE centcom_proposals
            ADD COLUMN "JobId" bigint,
            ADD COLUMN "ChangeNo" integer,
            ADD COLUMN "ContractId" uuid,
            ADD COLUMN "PreviousId" uuid REFERENCES centcom_proposals("Id") ON DELETE RESTRICT,
            ADD COLUMN "PriorTotal" numeric(18,2),
            ADD COLUMN "Adjustment" numeric(18,2),
            ADD FOREIGN KEY ("JobId","Operation","Customer","Quote","Version","ContractId")
                REFERENCES centcom_jobs(id,op,customer,quote,version,proposal) ON DELETE RESTRICT,
            ADD UNIQUE ("JobId","ChangeNo"),
            ADD CHECK(num_nonnulls("JobId","ChangeNo","ContractId","PreviousId","PriorTotal","Adjustment")=0 OR
                (num_nonnulls("JobId","ChangeNo","ContractId","PreviousId","PriorTotal","Adjustment")=6
                 AND "ChangeNo">0 AND "PriorTotal">=0 AND "PriorTotal"+"Adjustment">=0
                 AND ("Snapshot"::jsonb->>'Total')::numeric="PriorTotal"+"Adjustment"));
        CREATE UNIQUE INDEX proposal_original_version ON centcom_proposals ("Version")
            WHERE "JobId" IS NULL AND "State"<>'Revoked';
        DROP INDEX proposal_active_version;
        CREATE UNIQUE INDEX one_open_change ON centcom_proposals ("JobId")
            WHERE "JobId" IS NOT NULL AND "State" NOT IN ('Signed','Revoked');
        CREATE UNIQUE INDEX one_signed_successor ON centcom_proposals ("PreviousId")
            WHERE "JobId" IS NOT NULL AND "State" IN ('Signing','Signed');

        CREATE TRIGGER protect_change_files BEFORE UPDATE OR DELETE ON record_files
            FOR EACH ROW WHEN (OLD.category IN ('Change order','Signed change order'))
            EXECUTE FUNCTION retain_job_origin();

        CREATE FUNCTION retain_change_terms() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            IF (NEW."JobId",NEW."ChangeNo",NEW."ContractId",NEW."PreviousId",NEW."PriorTotal",NEW."Adjustment")
                IS DISTINCT FROM
               (OLD."JobId",OLD."ChangeNo",OLD."ContractId",OLD."PreviousId",OLD."PriorTotal",OLD."Adjustment") THEN
                RAISE EXCEPTION 'Change order terms are immutable';
            END IF;
            RETURN NEW;
        END $body$;
        CREATE TRIGGER retain_change_terms BEFORE UPDATE ON centcom_proposals
            FOR EACH ROW EXECUTE FUNCTION retain_change_terms();

        -- Derive balances only from fully archived signatures. Retries cannot apply a delta twice.
        CREATE VIEW centcom_contracts AS
        SELECT j.id,j.op,j.customer,j.quote,j.version,j.proposal,p."Recipient" recipient,p."Snapshot" snapshot,
            coalesce(c.last_number,0) last_number,coalesce(c.last_signed,j.proposal) last_signed,
            (p."Snapshot"::jsonb->>'Total')::numeric + coalesce(c.adjustments,0) current_total
        FROM centcom_jobs j JOIN centcom_proposals p ON p."Id"=j.proposal AND p."State"='Signed'
        LEFT JOIN LATERAL (
            SELECT max("ChangeNo") last_number,
                (array_agg("Id" ORDER BY "ChangeNo" DESC) FILTER(WHERE "State"='Signed'))[1] last_signed,
                sum("Adjustment") FILTER(WHERE "State"='Signed') adjustments
            FROM centcom_proposals WHERE "JobId"=j.id
        ) c ON true;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Retain contract history and use a forward migration.");
}
