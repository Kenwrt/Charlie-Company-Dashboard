using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261230080000_OfficialProposals")]
public sealed class OfficialProposals : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE centcom_proposals (
            "Id" uuid PRIMARY KEY,
            "Operation" int NOT NULL,
            "Customer" bigint NOT NULL,
            "Quote" int NOT NULL REFERENCES "QuoteCases"("Id") ON DELETE RESTRICT,
            "Version" int NOT NULL REFERENCES "QuoteVersions"("Id") ON DELETE RESTRICT,
            "PreparedBy" text NOT NULL,
            "PreparedAt" timestamptz NOT NULL,
            "Snapshot" text NOT NULL,
            "Recipient" text NOT NULL,
            "State" text NOT NULL CHECK ("State" IN ('Preparing','Ready','Sending','Sent','Failed','Revoked','Signing','Signed')),
            "Original" uuid NOT NULL UNIQUE,
            "Executed" uuid NOT NULL UNIQUE,
            "Evidence" uuid NOT NULL UNIQUE,
            "AccessHash" text UNIQUE,
            "Expires" timestamptz NOT NULL,
            "SentBy" text,
            "SentAt" timestamptz,
            "ProviderId" text,
            "OpenedAt" timestamptz,
            "AcceptedAt" timestamptz,
            "Signature" text,
            "RevokedAt" timestamptz,
            "RevokedBy" text,
            FOREIGN KEY ("Operation","Customer") REFERENCES "Customers"("LocalOperationId","Id") ON DELETE RESTRICT
        );
        CREATE UNIQUE INDEX proposal_active_version ON centcom_proposals ("Version") WHERE "State" <> 'Revoked';
        CREATE INDEX proposal_history ON centcom_proposals ("Quote","PreparedAt" DESC);
        CREATE INDEX proposal_pending ON centcom_proposals ("State") WHERE "State" IN ('Signing','Preparing');

        CREATE FUNCTION protect_centcom_artifacts() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            IF OLD.category IN ('Official proposal','Signed proposal','Signature evidence') THEN
                RAISE EXCEPTION 'Issued proposal artifacts must be retained';
            END IF;
            IF TG_OP='DELETE' THEN RETURN OLD; END IF;
            RETURN NEW;
        END $body$;
        CREATE TRIGGER protect_centcom_artifacts BEFORE UPDATE OR DELETE ON record_files
          FOR EACH ROW EXECUTE FUNCTION protect_centcom_artifacts();

        CREATE FUNCTION protect_centcom_proposal() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            IF TG_OP='DELETE' OR OLD."State" IN ('Signed','Revoked') OR
               (OLD."State"='Signing' AND NEW."State"<>'Signed') OR
               (OLD."Signature" IS NOT NULL AND OLD."Signature" IS DISTINCT FROM NEW."Signature") OR
               (OLD."Id",OLD."Operation",OLD."Customer",OLD."Quote",OLD."Version",OLD."PreparedAt",OLD."PreparedBy",
                OLD."Recipient",OLD."Snapshot",OLD."Original",OLD."Executed",OLD."Evidence",OLD."Expires")
               IS DISTINCT FROM
               (NEW."Id",NEW."Operation",NEW."Customer",NEW."Quote",NEW."Version",NEW."PreparedAt",NEW."PreparedBy",
                NEW."Recipient",NEW."Snapshot",NEW."Original",NEW."Executed",NEW."Evidence",NEW."Expires") THEN
                RAISE EXCEPTION 'Proposal history is immutable';
            END IF;
            RETURN NEW;
        END $body$;
        CREATE TRIGGER retain_proposals BEFORE UPDATE OR DELETE ON centcom_proposals
            FOR EACH ROW EXECUTE FUNCTION protect_centcom_proposal();
        """);
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Retain signed agreements and their evidence. Use a forward migration.");
}
