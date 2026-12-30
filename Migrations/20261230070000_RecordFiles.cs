using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261230070000_RecordFiles")]
public sealed class RecordFiles : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE record_files (
            id uuid PRIMARY KEY,
            op integer NOT NULL,
            customer bigint NOT NULL,
            estimate integer REFERENCES "HousecallProEstimates"("Id") ON DELETE RESTRICT,
            job integer REFERENCES "HousecallProJobs"("Id") ON DELETE RESTRICT,
            quote integer REFERENCES "QuoteCases"("Id") ON DELETE RESTRICT,
            origin text NOT NULL CHECK(origin IN ('upload','gallery','task')),
            source_id integer,
            object_key text NOT NULL UNIQUE,
            filename text NOT NULL,
            mime text NOT NULL,
            size_bytes bigint NOT NULL CHECK(size_bytes>0),
            digest text NOT NULL,
            category text NOT NULL,
            actor text NOT NULL,
            captured timestamptz NOT NULL,
            created timestamptz NOT NULL DEFAULT now(),
            verified timestamptz,
            archived timestamptz,
            archived_by text,
            FOREIGN KEY (op,customer) REFERENCES "Customers"("LocalOperationId","Id") ON DELETE RESTRICT,
            UNIQUE(origin,source_id),
            CHECK (num_nonnulls(estimate,job,quote)<=1),
            CHECK ((origin='upload' AND source_id IS NULL) OR (origin<>'upload' AND source_id IS NOT NULL AND quote IS NOT NULL))
        );
        CREATE INDEX record_files_customer ON record_files(op,customer,captured DESC);
        CREATE TABLE record_file_events (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            file_id uuid NOT NULL REFERENCES record_files(id) ON DELETE RESTRICT,
            actor text NOT NULL,
            action text NOT NULL,
            recorded timestamptz NOT NULL DEFAULT now()
        );
        CREATE INDEX record_file_events_file ON record_file_events(file_id,recorded);

        CREATE VIEW record_file_targets AS
        SELECT "LocalOperationId" op,"Id" customer,'customer' kind,"Id" target,'Customer' label FROM "Customers"
        UNION ALL SELECT "LocalOperationId","CustomerId",'estimate',"Id",'Estimate '||coalesce(nullif("EstimateNumber",''),'#'||"Id") FROM "HousecallProEstimates"
        UNION ALL SELECT "LocalOperationId","CustomerId",'job',"Id",'Job '||coalesce(nullif("JobNumber",''),'#'||"Id") FROM "HousecallProJobs"
        UNION ALL SELECT "LocalOperationId","CustomerId",'quote',"Id",'Workspace #'||"Id" FROM "QuoteCases";

        CREATE VIEW record_file_sources AS
        SELECT 'gallery' origin,i."Id" source_id,q."LocalOperationId" op,q."CustomerId" customer,q."Id" quote,i."CapturedAt" captured
        FROM "EstimateMediaItems" i JOIN "EstimateMediaLinks" l ON l."Id"=i."LinkId"
        JOIN "QuoteCases" q ON q."Id"=l."QuoteId" AND q."LocalOperationId"=l."LocalOperationId" AND q."HousecallProQuoteId"=l."EstimateId"
        WHERE i."RemovedAt" IS NULL AND i."State"<>'Storing'
        UNION ALL
        SELECT 'task',p."Id",q."LocalOperationId",q."CustomerId",q."Id",p."CapturedAt"
        FROM "QuoteProjectTaskPhotos" p JOIN "QuoteProjectTasks" t ON t."Id"=p."QuoteProjectTaskId"
        JOIN "QuoteCases" q ON q."Id"=t."QuoteCaseId" WHERE p."RemovedAt" IS NULL;

        -- Recheck live ownership and removals on every read. A moved record never exposes the old customer's files.
        CREATE VIEW record_file_library AS
        SELECT f.*,t.label,t.kind,t.target FROM record_files f
        JOIN record_file_targets t ON t.op=f.op AND t.customer=f.customer
          AND t.kind=CASE WHEN f.quote IS NOT NULL THEN 'quote' WHEN f.estimate IS NOT NULL THEN 'estimate'
                          WHEN f.job IS NOT NULL THEN 'job' ELSE 'customer' END
          AND t.target=coalesce(f.quote,f.estimate,f.job,f.customer)
        WHERE f.verified IS NOT NULL AND f.archived IS NULL AND
          (f.origin='upload' OR EXISTS (SELECT 1 FROM record_file_sources s
             WHERE s.origin=f.origin AND s.source_id=f.source_id AND s.quote=f.quote AND s.op=f.op AND s.customer=f.customer));
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Keep the object index and audit history. Roll back the application independently.");
}
