using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace IsoSwitch.Infrastructure.Persistence.Migrations;

[DbContext(typeof(IsoSwitchDbContext))]
[Migration(LinkedReversalAudit.MigrationId)]
public sealed class LinkedReversalAudit : Migration
{
    public const string MigrationId = "20261216000100_LinkedReversalAudit";

    // Adoption may already have created the current model via EnsureCreated.
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE iso_message_logs ADD COLUMN IF NOT EXISTS "ReversalId" uuid;
        CREATE UNIQUE INDEX IF NOT EXISTS "UX_iso_logs_original"
            ON iso_message_logs ("TraceId", "Direction") WHERE "ReversalId" IS NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS "UX_iso_logs_reversal"
            ON iso_message_logs ("TraceId", "Direction", "ReversalId") WHERE "ReversalId" IS NOT NULL;
        DROP INDEX IF EXISTS "IX_iso_message_logs_TraceId_Direction";
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE iso_message_logs IN ACCESS EXCLUSIVE MODE;
        DO $guard$
        BEGIN
            IF EXISTS (SELECT 1 FROM iso_message_logs WHERE "ReversalId" IS NOT NULL) THEN
                RAISE EXCEPTION 'Cannot discard reversal audit identities; retain schema and roll forward';
            END IF;
        END;
        $guard$;
        CREATE UNIQUE INDEX "IX_iso_message_logs_TraceId_Direction" ON iso_message_logs ("TraceId", "Direction");
        DROP INDEX "UX_iso_logs_reversal";
        DROP INDEX "UX_iso_logs_original";
        ALTER TABLE iso_message_logs DROP COLUMN "ReversalId";
        """);
}
