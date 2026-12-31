using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261231060000_JobTime")]
public sealed class JobTime : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE workforce_rates (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            worker bigint NOT NULL REFERENCES workforce_people(id) ON DELETE RESTRICT,
            effective date NOT NULL,
            hourly numeric(12,2) NOT NULL CHECK(hourly>0),
            actor text NOT NULL, created timestamptz NOT NULL DEFAULT now(),
            UNIQUE(worker,id)
        );
        CREATE INDEX workforce_rate_history ON workforce_rates(worker,effective DESC,id DESC);
        CREATE TRIGGER retain_rates BEFORE UPDATE OR DELETE ON workforce_rates
            FOR EACH ROW EXECUTE FUNCTION workforce_retain();

        ALTER TABLE workforce_assignments ADD UNIQUE(id,worker);
        CREATE TABLE workforce_time (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            assignment bigint NOT NULL, worker bigint NOT NULL,
            worker_kind text NOT NULL CHECK(worker_kind IN ('Employee','Contractor')),
            workday date NOT NULL, zone text NOT NULL,
            attendance text NOT NULL CHECK(attendance IN ('Present','Absent','Excused')),
            started timestamptz, finished timestamptz,
            break_minutes integer NOT NULL DEFAULT 0 CHECK(break_minutes BETWEEN 0 AND 1500),
            minutes integer GENERATED ALWAYS AS
                (floor(extract(epoch FROM (finished-started))/60)::integer-break_minutes) STORED,
            actor text NOT NULL, recorded timestamptz NOT NULL DEFAULT now(),
            closed_by text, closed_at timestamptz,
            approved_by text, approved_at timestamptz, rate_id bigint, cost numeric(16,2),
            voided_by text, voided_at timestamptz, reason varchar(240),
            FOREIGN KEY(assignment,worker) REFERENCES workforce_assignments(id,worker) ON DELETE RESTRICT,
            FOREIGN KEY(worker,rate_id) REFERENCES workforce_rates(worker,id) ON DELETE RESTRICT,
            CHECK((attendance='Present' AND started IS NOT NULL AND
                ((finished IS NULL AND break_minutes=0) OR (finished IS NOT NULL AND minutes BETWEEN 1 AND 1500)))
                OR (attendance<>'Present' AND started IS NULL AND finished IS NULL AND break_minutes=0)),
            CHECK((approved_at IS NULL AND approved_by IS NULL AND rate_id IS NULL AND cost IS NULL) OR
                (approved_at IS NOT NULL AND approved_by IS NOT NULL AND finished IS NOT NULL AND cost IS NOT NULL AND cost>=0)),
            CHECK(num_nonnulls(voided_by,voided_at,reason) IN (0,3))
        );
        CREATE UNIQUE INDEX workforce_clock ON workforce_time(worker)
            WHERE attendance='Present' AND finished IS NULL AND voided_at IS NULL;
        CREATE INDEX workforce_day ON workforce_time(worker,workday);
        CREATE INDEX workforce_time_job ON workforce_time(assignment,workday);
        CREATE FUNCTION protect_workforce_time() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            IF TG_OP='DELETE' OR OLD.voided_at IS NOT NULL OR
                (OLD.worker,OLD.assignment,OLD.worker_kind,OLD.workday,OLD.zone,OLD.attendance,OLD.started,OLD.actor,OLD.recorded)
                IS DISTINCT FROM
                (NEW.worker,NEW.assignment,NEW.worker_kind,NEW.workday,NEW.zone,NEW.attendance,NEW.started,NEW.actor,NEW.recorded)
                OR (OLD.finished IS NOT NULL AND (OLD.finished,OLD.break_minutes,OLD.closed_by,OLD.closed_at)
                    IS DISTINCT FROM (NEW.finished,NEW.break_minutes,NEW.closed_by,NEW.closed_at))
                OR (OLD.approved_at IS NOT NULL AND (OLD.approved_at,OLD.approved_by,OLD.rate_id,OLD.cost)
                    IS DISTINCT FROM (NEW.approved_at,NEW.approved_by,NEW.rate_id,NEW.cost)) THEN
                RAISE EXCEPTION 'Retain recorded time and approved costs';
            END IF;
            RETURN NEW;
        END $body$;
        CREATE TRIGGER retain_time BEFORE UPDATE OR DELETE ON workforce_time
            FOR EACH ROW EXECUTE FUNCTION protect_workforce_time();
        CREATE TABLE workforce_expenses (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            op integer NOT NULL,customer bigint NOT NULL,work bigint,job integer REFERENCES "HousecallProJobs"("Id"),
            incurred date NOT NULL,category text NOT NULL CHECK(category IN ('Materials','Equipment','Permit','Other')),
            reference varchar(120) NOT NULL,amount numeric(14,2) NOT NULL CHECK(amount<>0),
            actor text NOT NULL,created timestamptz NOT NULL DEFAULT now(),
            voided_by text,voided_at timestamptz,reason varchar(240),
            CHECK(num_nonnulls(job,work)=1 AND num_nonnulls(voided_by,voided_at,reason) IN (0,3)),
            FOREIGN KEY(op,customer) REFERENCES "Customers"("LocalOperationId","Id"),
            FOREIGN KEY(op,customer,work) REFERENCES centcom_jobs(op,customer,id)
        );
        CREATE UNIQUE INDEX expense_work_ref ON workforce_expenses(work,lower(reference)) WHERE voided_at IS NULL AND work IS NOT NULL;
        CREATE UNIQUE INDEX expense_job_ref ON workforce_expenses(job,lower(reference)) WHERE voided_at IS NULL AND job IS NOT NULL;
        CREATE TRIGGER retain_expenses BEFORE UPDATE OR DELETE ON workforce_expenses
            FOR EACH ROW WHEN (OLD.voided_at IS NOT NULL) EXECUTE FUNCTION workforce_retain();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Retain time and cost history. Use a forward migration.");
}
