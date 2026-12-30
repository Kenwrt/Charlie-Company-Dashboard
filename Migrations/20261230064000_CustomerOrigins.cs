using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261230064000_CustomerOrigins")]
public sealed class CustomerOrigins : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "HousecallProEstimates" ADD COLUMN "ProviderOptionIds" text[];
        ALTER TABLE "HousecallProJobs" ADD COLUMN "ProviderOriginIds" text[];
        DO $seed$
        BEGIN
            IF to_regclass('pg_temp.centcom_options') IS NOT NULL THEN
                UPDATE "HousecallProEstimates" e SET "ProviderOptionIds"=s.ids
                FROM pg_temp.centcom_options s WHERE s.op=e."LocalOperationId" AND s.kind='estimates' AND s.external=e."ExternalId"
                  AND s.customer=e."HousecallProCustomerId";
                UPDATE "HousecallProJobs" j SET "ProviderOriginIds"=s.ids
                FROM pg_temp.centcom_options s WHERE s.op=j."LocalOperationId" AND s.kind='jobs' AND s.external=j."ExternalId"
                  AND s.customer=j."HousecallProCustomerId";
            END IF;
        END $seed$;
        CREATE OR REPLACE VIEW "CustomerEstimateJobs" AS
        SELECT j."LocalOperationId",j."CustomerId",e."Id" AS "EstimateId",j."Id" AS "JobId"
        FROM "HousecallProJobs" j JOIN "HousecallProEstimates" e ON e."LocalOperationId"=j."LocalOperationId"
         AND e."CustomerId"=j."CustomerId" AND (e."ExternalId"=j."OriginalEstimateExternalId"
         OR j."OriginalEstimateExternalId"=ANY(e."ProviderOptionIds")
         OR e."ProviderOptionIds" && j."ProviderOriginIds" OR e."ExternalId"=ANY(j."ProviderOriginIds"))
        UNION
        SELECT q."LocalOperationId",q."CustomerId",e."Id",j."Id"
        FROM "QuoteCases" q JOIN "HousecallProEstimates" e ON e."LocalOperationId"=q."LocalOperationId"
         AND e."CustomerId"=q."CustomerId" AND e."ExternalId"=q."HousecallProQuoteId"
        JOIN "HousecallProJobs" j ON j."LocalOperationId"=q."LocalOperationId"
         AND j."CustomerId"=q."CustomerId" AND j."ExternalId"=q."HousecallProJobId";
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Preserve provider lineage with a forward migration.");
}
