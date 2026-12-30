using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261230090000_SignedEstimateJobs")]
public sealed class SignedEstimateJobs : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        -- Keep the signed snapshot as the contract of record. Never manufacture an HCP external ID.
        ALTER TABLE centcom_proposals ADD UNIQUE ("Id","Operation","Customer","Quote","Version","State");
        CREATE TABLE centcom_jobs (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            op integer NOT NULL,
            customer bigint NOT NULL,
            quote integer NOT NULL UNIQUE,
            version integer NOT NULL UNIQUE,
            proposal uuid NOT NULL UNIQUE,
            signed_state text NOT NULL DEFAULT 'Signed' CHECK(signed_state='Signed'),
            provider_estimate text,
            provider_job text,
            created timestamptz NOT NULL DEFAULT now(),
            created_by text NOT NULL,
            UNIQUE(op,customer,id),
            UNIQUE(op,provider_estimate),
            UNIQUE(op,provider_job),
            FOREIGN KEY(proposal,op,customer,quote,version,signed_state)
                REFERENCES centcom_proposals("Id","Operation","Customer","Quote","Version","State") ON DELETE RESTRICT
        );
        CREATE INDEX centcom_jobs_operation ON centcom_jobs(op,created DESC);
        CREATE FUNCTION retain_job_origin() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            RAISE EXCEPTION 'Keep the original signed job and its history';
        END $body$;
        CREATE TRIGGER retain_job_origin BEFORE UPDATE OR DELETE ON centcom_jobs
            FOR EACH ROW EXECUTE FUNCTION retain_job_origin();

        -- Apply the same ownership checks to linked records after each provider sync.
        CREATE VIEW centcom_job_sources AS
        SELECT j.id,j.op,j.customer,'quote' AS kind,q."Id"::bigint AS target
        FROM centcom_jobs j JOIN "QuoteCases" q ON q."Id"=j.quote AND q."LocalOperationId"=j.op AND q."CustomerId"=j.customer
        UNION
        SELECT j.id,j.op,j.customer,'estimate',e."Id"
        FROM centcom_jobs j JOIN "HousecallProEstimates" e ON e."LocalOperationId"=j.op AND e."CustomerId"=j.customer
            AND e."ExternalId"=j.provider_estimate
        UNION
        SELECT j.id,j.op,j.customer,'job',h."Id"
        FROM centcom_jobs j JOIN "HousecallProJobs" h ON h."LocalOperationId"=j.op AND h."CustomerId"=j.customer
        WHERE h."ExternalId"=j.provider_job OR EXISTS (
            SELECT 1 FROM "CustomerEstimateJobs" x JOIN "HousecallProEstimates" e ON e."Id"=x."EstimateId"
            WHERE x."JobId"=h."Id" AND x."LocalOperationId"=j.op AND x."CustomerId"=j.customer AND e."ExternalId"=j.provider_estimate);

        ALTER TABLE record_files ADD COLUMN work bigint,
            ADD FOREIGN KEY (op,customer,work) REFERENCES centcom_jobs(op,customer,id) ON DELETE RESTRICT,
            ADD CHECK(work IS NULL OR (origin='upload' AND num_nonnulls(estimate,job,quote)=0));
        ALTER VIEW record_file_targets RENAME TO record_file_base_targets;
        CREATE VIEW record_file_targets AS
            SELECT * FROM record_file_base_targets
            UNION ALL SELECT op,customer,'work',id,'CentCom job CC-'||id FROM centcom_jobs;

        CREATE OR REPLACE VIEW record_file_library AS
        SELECT f.id,f.op,f.customer,f.estimate,f.job,f.quote,f.origin,f.source_id,f.object_key,
            f.filename,f.mime,f.size_bytes,f.digest,f.category,f.actor,f.captured,f.created,f.verified,
            f.archived,f.archived_by,t.label,t.kind,t.target
        FROM record_files f JOIN record_file_targets t ON t.op=f.op AND t.customer=f.customer
          AND t.kind=CASE WHEN f.work IS NOT NULL THEN 'work' WHEN f.quote IS NOT NULL THEN 'quote'
                          WHEN f.estimate IS NOT NULL THEN 'estimate' WHEN f.job IS NOT NULL THEN 'job' ELSE 'customer' END
          AND t.target=coalesce(f.work,f.quote,f.estimate,f.job,f.customer)
        WHERE f.verified IS NOT NULL AND f.archived IS NULL AND
          (f.origin='upload' OR EXISTS (SELECT 1 FROM record_file_sources s
             WHERE s.origin=f.origin AND s.source_id=f.source_id AND s.quote=f.quote AND s.op=f.op AND s.customer=f.customer));
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Retain job history. Use a forward migration.");
}
