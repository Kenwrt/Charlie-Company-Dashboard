using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261212230000_AddCompanyCamAccounts")]
public sealed class AddCompanyCamAccounts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "CompanyCamAccounts" (
            "Id" character varying(160) NOT NULL PRIMARY KEY,
            "Name" character varying(200) NOT NULL,
            "ProtectedKey" text NOT NULL
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable("CompanyCamAccounts");
}
