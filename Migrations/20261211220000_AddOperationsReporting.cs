using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261211220000_AddOperationsReporting")]
public sealed class AddOperationsReporting : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE "OperationsReportEntries" (
                "Id" uuid NOT NULL PRIMARY KEY,
                "LocalOperationId" integer NOT NULL REFERENCES "LocalOperations" ("Id") ON DELETE RESTRICT,
                "PayeeId" varchar(450) NOT NULL,
                "ActorId" varchar(450) NOT NULL,
                "Kind" varchar(20) NOT NULL,
                "Period" date NOT NULL,
                "Revision" integer NOT NULL,
                "UniqueReference" varchar(220),
                "RecordedAt" timestamptz NOT NULL,
                "Details" text NOT NULL
            );

            CREATE UNIQUE INDEX "IX_OperationsReportEntries_StreamRevision"
                ON "OperationsReportEntries" ("LocalOperationId", "PayeeId", "Period", "Revision");
            CREATE UNIQUE INDEX "IX_OperationsReportEntries_UniqueReference"
                ON "OperationsReportEntries" ("UniqueReference");
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable("OperationsReportEntries");
}
