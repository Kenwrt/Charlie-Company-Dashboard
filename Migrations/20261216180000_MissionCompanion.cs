using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261216180000_MissionCompanion")]
public sealed class MissionCompanion : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE mission_dispatch (
            seq bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            operation uuid NOT NULL, local_id integer NOT NULL, account text NOT NULL,
            kind integer NOT NULL, external_id text NOT NULL, version timestamptz NOT NULL,
            payload jsonb NOT NULL, UNIQUE(operation,local_id,account,kind,external_id));
        CREATE INDEX mission_page ON mission_dispatch(operation,local_id,account,seq);
        CREATE TABLE mission_nonce(operation uuid NOT NULL, nonce uuid NOT NULL,
            received timestamptz NOT NULL DEFAULT now(), PRIMARY KEY(operation,nonce));
        CREATE INDEX mission_nonce_expiry ON mission_nonce(received);
        CREATE TABLE mission_reference(
            operation uuid NOT NULL, local_id integer NOT NULL, account text NOT NULL,
            entry uuid NOT NULL, external_id text NOT NULL, kind text NOT NULL,
            revision integer NOT NULL, withdrawn boolean NOT NULL, event_key text NOT NULL,
            received timestamptz NOT NULL DEFAULT now(), PRIMARY KEY(operation,local_id,account,entry));
        CREATE INDEX mission_timeline ON mission_reference(operation,local_id,account,external_id);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE mission_reference, mission_nonce, mission_dispatch;");
}
