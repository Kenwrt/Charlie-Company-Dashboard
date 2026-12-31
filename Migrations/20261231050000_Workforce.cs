using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261231050000_Workforce")]
public sealed class Workforce : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE workforce_people (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            op integer NOT NULL REFERENCES "LocalOperations"("Id") ON DELETE RESTRICT,
            display_name varchar(120) NOT NULL CHECK(length(trim(display_name))>0),
            kind text NOT NULL CHECK(kind IN ('Employee','Contractor')),
            trade varchar(100) NOT NULL,
            active boolean NOT NULL DEFAULT true,
            revision integer NOT NULL DEFAULT 1,
            changed_by text NOT NULL,
            changed_at timestamptz NOT NULL DEFAULT now(),
            UNIQUE(op,id)
        );
        CREATE INDEX workforce_directory ON workforce_people(op,active,display_name);

        -- Separate from customer files. Object keys never include names or tax IDs.
        CREATE TABLE workforce_files (
            id uuid PRIMARY KEY,
            op integer NOT NULL,
            worker bigint NOT NULL,
            category text NOT NULL CHECK(category IN ('Private profile','Tax form','Agreement','Identification','Insurance','License','Other')),
            extension text NOT NULL CHECK(extension IN ('json','pdf','jpg','png')),
            object_key text UNIQUE NOT NULL,
            size_bytes bigint NOT NULL CHECK(size_bytes>0),
            digest text NOT NULL,
            actor text NOT NULL,
            created timestamptz NOT NULL DEFAULT now(),
            verified timestamptz,
            FOREIGN KEY(op,worker) REFERENCES workforce_people(op,id) ON DELETE RESTRICT
        );
        CREATE INDEX workforce_versions ON workforce_files(worker,created DESC);

        CREATE TABLE workforce_assignments (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            op integer NOT NULL,
            worker bigint NOT NULL,
            customer bigint NOT NULL,
            work bigint,
            job integer REFERENCES "HousecallProJobs"("Id") ON DELETE RESTRICT,
            duty varchar(100) NOT NULL CHECK(length(trim(duty))>0),
            assigned timestamptz NOT NULL DEFAULT now(),
            assigned_by text NOT NULL,
            ended timestamptz,
            ended_by text,
            CHECK(num_nonnulls(work,job)=1 AND (ended IS NULL)=(ended_by IS NULL)),
            FOREIGN KEY(op,worker) REFERENCES workforce_people(op,id) ON DELETE RESTRICT,
            FOREIGN KEY(op,customer) REFERENCES "Customers"("LocalOperationId","Id") ON DELETE RESTRICT,
            FOREIGN KEY(op,customer,work) REFERENCES centcom_jobs(op,customer,id) ON DELETE RESTRICT
        );
        CREATE UNIQUE INDEX workforce_active_work ON workforce_assignments(work,worker)
            WHERE ended IS NULL AND work IS NOT NULL;
        CREATE UNIQUE INDEX workforce_active_job ON workforce_assignments(job,worker)
            WHERE ended IS NULL AND job IS NOT NULL;
        CREATE INDEX workforce_by_worker ON workforce_assignments(worker,assigned DESC);

        CREATE TABLE workforce_events (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            worker bigint NOT NULL REFERENCES workforce_people(id) ON DELETE RESTRICT,
            actor text NOT NULL, action text NOT NULL,
            file_id uuid REFERENCES workforce_files(id) ON DELETE RESTRICT,
            assignment bigint REFERENCES workforce_assignments(id) ON DELETE RESTRICT,
            recorded timestamptz NOT NULL DEFAULT now(),
            prior jsonb, updated jsonb
        );
        CREATE INDEX workforce_history ON workforce_events(worker,recorded DESC);
        CREATE FUNCTION workforce_audit_person() RETURNS trigger LANGUAGE plpgsql AS $audit$
        BEGIN
            INSERT INTO workforce_events(worker,actor,action,prior,updated)
            VALUES(NEW.id,NEW.changed_by,CASE WHEN TG_OP='INSERT' THEN 'Created worker'
                WHEN NEW.active<>OLD.active THEN CASE WHEN NEW.active THEN 'Reactivated worker' ELSE 'Deactivated worker' END
                ELSE 'Edited worker' END,to_jsonb(OLD),to_jsonb(NEW));
            RETURN NEW;
        END $audit$;
        CREATE TRIGGER workforce_edit AFTER INSERT OR UPDATE ON workforce_people
            FOR EACH ROW EXECUTE FUNCTION workforce_audit_person();
        CREATE FUNCTION workforce_retain() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            RAISE EXCEPTION 'Workforce history is retained';
        END $body$;
        CREATE TRIGGER workforce_audit_retain BEFORE UPDATE OR DELETE ON workforce_events
            FOR EACH ROW EXECUTE FUNCTION workforce_retain();
        CREATE TRIGGER workforce_file_retain BEFORE UPDATE OR DELETE ON workforce_files
            FOR EACH ROW WHEN (OLD.verified IS NOT NULL) EXECUTE FUNCTION workforce_retain();
        CREATE TRIGGER workforce_assignment_retain BEFORE UPDATE OR DELETE ON workforce_assignments
            FOR EACH ROW WHEN (OLD.ended IS NOT NULL) EXECUTE FUNCTION workforce_retain();
        """);
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Keep worker records, files and assignment history. Use a forward migration.");
}
