using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261231080000_CustomerMessages")]
public sealed class CustomerMessages : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql("""
        CREATE TABLE customer_messages (
            id uuid PRIMARY KEY, op integer NOT NULL, customer bigint NOT NULL,
            kind text NOT NULL CHECK(kind IN ('customer','estimate','quote','job','work')),
            target bigint NOT NULL, channel text NOT NULL CHECK(channel IN ('Email','SMS')),
            direction text NOT NULL CHECK(direction IN ('Inbound','Outbound')),
            occurred timestamptz NOT NULL, source text NOT NULL, fingerprint text NOT NULL,
            payload text NOT NULL, actor text NOT NULL, recorded timestamptz NOT NULL DEFAULT now(),
            FOREIGN KEY(op,customer) REFERENCES "Customers"("LocalOperationId","Id"),
            UNIQUE(op,source,fingerprint)
        );
        CREATE INDEX customer_timeline ON customer_messages(op,customer,occurred DESC);
        CREATE TRIGGER retain_messages BEFORE UPDATE OR DELETE ON customer_messages
            FOR EACH ROW EXECUTE FUNCTION workforce_retain();

        CREATE TABLE customer_message_access (
            op integer NOT NULL, customer bigint NOT NULL, kind text NOT NULL,target bigint NOT NULL,
            actor text NOT NULL, viewed timestamptz NOT NULL DEFAULT now()
        );
        CREATE TRIGGER retain_message_access BEFORE UPDATE OR DELETE ON customer_message_access
            FOR EACH ROW EXECUTE FUNCTION workforce_retain();

        -- Only explicit relationships, never name, address or phone similarity.
        CREATE VIEW message_relationships AS
            SELECT op,customer,'work'::text AS origin,id AS origin_id,kind,target FROM centcom_job_sources
            UNION ALL
            SELECT "LocalOperationId","CustomerId",'job',"JobId",'estimate',"EstimateId" FROM "CustomerEstimateJobs"
            UNION ALL
            SELECT q."LocalOperationId",q."CustomerId",'quote',q."Id",'estimate',e."Id"
            FROM "QuoteCases" q JOIN "HousecallProEstimates" e ON e."LocalOperationId"=q."LocalOperationId"
                AND e."CustomerId"=q."CustomerId" AND e."ExternalId"=q."HousecallProQuoteId"
            UNION ALL
            SELECT q."LocalOperationId",q."CustomerId",'quote',q."Id",'job',j."Id"
            FROM "QuoteCases" q JOIN "HousecallProJobs" j ON j."LocalOperationId"=q."LocalOperationId"
                AND j."CustomerId"=q."CustomerId" AND j."ExternalId"=q."HousecallProJobId";

        -- Project existing delivery evidence without duplicating records or revealing signing URLs.
        CREATE VIEW customer_message_history AS
            SELECT op,customer,kind,target,id,channel,direction,occurred,source,payload,
                NULL::text AS contact,NULL::text AS subject,NULL::text AS body,false AS admin_only
            FROM customer_messages
            UNION ALL
            SELECT e."LocalOperationId",e."CustomerId",'estimate',e."Id",NULL,
                CASE WHEN lower(c."CommunicationType")='email' THEN 'Email' ELSE 'SMS' END,
                c."Direction",c."EnteredAt",'Estimate log',NULL,NULL,'Logged communication',c."Notes",false
            FROM "HousecallProEstimateCommunications" c JOIN "HousecallProEstimates" e ON e."Id"=c."HousecallProEstimateId"
            WHERE lower(c."CommunicationType") IN ('email','sms','text','text message')
            UNION ALL
            SELECT "Operation","Customer",CASE WHEN "JobId" IS NULL THEN 'quote' ELSE 'work' END,
                coalesce("JobId","Quote"),NULL,'Email','Outbound',"SentAt",'CentCom',NULL,"Recipient",
                CASE WHEN "JobId" IS NULL THEN 'Proposal' ELSE 'Change order #'||"ChangeNo" END,
                'Email accepted by provider. Private signing link omitted.',false
            FROM centcom_proposals WHERE "SentAt" IS NOT NULL
            UNION ALL
            SELECT op,customer,'work',work,NULL,'Email','Outbound',delivered_at,'Billing log',NULL,NULL,
                'Invoice CC-INV-'||id,'Email delivery recorded for '||delivered::text||'.',true
            FROM billing_invoices WHERE method='Email' AND delivered_at IS NOT NULL;
        """);

    protected override void Down(MigrationBuilder migrationBuilder)=>
        throw new NotSupportedException("Retain customer correspondence. Use a forward migration.");
}
