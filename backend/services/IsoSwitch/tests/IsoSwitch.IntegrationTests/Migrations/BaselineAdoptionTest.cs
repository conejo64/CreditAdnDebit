using FluentAssertions;
using IsoSwitch.Infrastructure.Persistence;
using IsoSwitch.Infrastructure.Persistence.Migrations;
using IsoSwitch.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace IsoSwitch.IntegrationTests.Migrations;

/// <summary>
/// With a second migration, an unversioned schema must be verified and adopted manually.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
[Trait(Category.TraitName, Category.Integration)]
public sealed class BaselineAdoptionTest
{
    private readonly PostgresFixture _fixture;

    public BaselineAdoptionTest(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    // History: observed 2026-10-06 on postgres:16-alpine with HEAD 364a091 (old chain):
    //   Npgsql.PostgresException : 42P07: relation "AuditEvents" already exists
    // at NpgsqlMigrator.MigrateAsync, when Migrate() ran on an EnsureCreated() database.
    [Fact(DisplayName = "An unversioned current schema requires explicit adoption before migration")]
    public async Task EnsureCreated_database_requires_manual_adoption_of_current_schema()
    {
        var options = await _fixture.CreateOptionsAsync();
        await using var db = new IsoSwitchDbContext(options);

        await db.Database.EnsureCreatedAsync();
        (await db.Database.GetAppliedMigrationsAsync()).Should().BeEmpty("EnsureCreated never writes migration history");

        var adopted = await MigrationBaselineAdoption.TryAdoptBaselineAsync(db, NullLogger.Instance);
        adopted.Should().BeFalse("automatic adoption is unsafe after the baseline");
        (await db.Database.GetAppliedMigrationsAsync()).Should().BeEmpty();

        // This disposable schema was just created from the current model, not a historical one.
        var history = db.GetService<IHistoryRepository>();
        await db.Database.ExecuteSqlRawAsync(history.GetCreateIfNotExistsScript());
        foreach (var id in new[] { MigrationBaselineAdoption.BaselineMigrationId, LinkedReversalAudit.MigrationId, ClaimLinkedReversal.MigrationId, CleanDatabaseMigrateTest.IssuerOperationsMigrationId })
            await db.Database.ExecuteSqlRawAsync(history.GetInsertScript(new HistoryRow(id, ProductInfo.GetVersion())));

        await db.Database.MigrateAsync();

        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        applied.Should().Equal(MigrationBaselineAdoption.BaselineMigrationId, LinkedReversalAudit.MigrationId, ClaimLinkedReversal.MigrationId, CleanDatabaseMigrateTest.IssuerOperationsMigrationId);
        (await CountHistoryRowsAsync(db)).Should().Be(4);
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();

        var again = await MigrationBaselineAdoption.TryAdoptBaselineAsync(db, NullLogger.Instance);
        again.Should().BeFalse("adoption is idempotent once a migration is recorded");
        (await CountHistoryRowsAsync(db)).Should().Be(4);
    }

    [Fact(DisplayName = "An empty database is not adopted; Migrate() owns it")]
    public async Task Empty_database_is_left_to_migrate()
    {
        var options = await _fixture.CreateOptionsAsync();
        await using var db = new IsoSwitchDbContext(options);

        var adopted = await MigrationBaselineAdoption.TryAdoptBaselineAsync(db, NullLogger.Instance);

        adopted.Should().BeFalse("there is no schema to adopt");
        (await db.Database.GetAppliedMigrationsAsync()).Should().BeEmpty();

        await db.Database.MigrateAsync();
        (await CountHistoryRowsAsync(db)).Should().Be(4);
    }

    private static async Task<int> CountHistoryRowsAsync(IsoSwitchDbContext db)
    {
        var count = await db.Database
            .SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM \"__EFMigrationsHistory\"")
            .ToListAsync();
        return count.Single();
    }
}
