using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace IsoSwitch.Infrastructure.Persistence.Migrations;

[DbContext(typeof(IsoSwitchDbContext))]
[Migration(ClaimLinkedReversal.MigrationId)]
public sealed class ClaimLinkedReversal : Migration
{
    public const string MigrationId = "20261222000100_ClaimLinkedReversal";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "ReversalAttempts" (
            "TraceId" text NOT NULL, "ReversalId" uuid NOT NULL,
            "Rrn" text NOT NULL, "CreatedOn" timestamptz NOT NULL,
            "Outcome" text NOT NULL, "ResponseCode" text NOT NULL,
            CONSTRAINT "PK_ReversalAttempts" PRIMARY KEY ("TraceId", "ReversalId")
        );
        CREATE UNIQUE INDEX "IX_ReversalAttempts_TraceId"
            ON "ReversalAttempts" ("TraceId") WHERE "Outcome" <> 'DECLINED';
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE "ReversalAttempts" IN ACCESS EXCLUSIVE MODE;
        DO $guard$
        BEGIN
            IF EXISTS (SELECT 1 FROM "ReversalAttempts") THEN
                RAISE EXCEPTION 'Cannot discard reversal claims; retain schema and roll forward';
            END IF;
        END;
        $guard$;
        DROP TABLE "ReversalAttempts";
        """);
}
