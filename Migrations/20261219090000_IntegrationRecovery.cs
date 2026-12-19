using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261219090000_IntegrationRecovery")]
public sealed class IntegrationRecovery : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql("""
        CREATE TABLE integration_recovery (
          id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, local_id integer NOT NULL REFERENCES "LocalOperations"("Id"),
          destination text NOT NULL, actor text NOT NULL, requested timestamptz NOT NULL DEFAULT now(),
          started timestamptz, finished timestamptz, result text NOT NULL DEFAULT 'Queued');
        CREATE UNIQUE INDEX recovery_pending ON integration_recovery(local_id,destination) WHERE finished IS NULL;
        CREATE TABLE cam_recovery_photo (
          local_id integer NOT NULL, project text NOT NULL, source integer NOT NULL, sent timestamptz NOT NULL DEFAULT now(),
          remote_id text, PRIMARY KEY(local_id,project,source));
        """);
    protected override void Down(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql("DROP TABLE cam_recovery_photo, integration_recovery;");
}
