using CardVault.Infrastructure.Persistence;
using CardVault.Infrastructure.Persistence.Migrations;
using CardVault.IntegrationTests.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace CardVault.IntegrationTests.Migrations;

/// <summary>
/// Gate 0 / T7: a database provisioned with <c>EnsureCreated()</c> (the Development path) has the
/// whole schema but no <c>__EFMigrationsHistory</c> table. Running <c>Migrate()</c> on it would try to
/// create every table again. <see cref="MigrationBaselineAdoption"/> could insert the baseline row while
/// the chain was only the baseline. With later migrations such a database holds the current model, not the
/// baseline, so adoption is refused and left to a person (docs/runbooks/cardvault-migration-baseline.md).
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

    [Fact(DisplayName = "An EnsureCreated database is not adopted once the chain has later migrations")]
    public async Task EnsureCreated_database_is_not_adopted()
    {
        var options = await _fixture.CreateOptionsAsync();
        await using var db = new CardVaultDbContext(options);

        await db.Database.EnsureCreatedAsync();
        (await db.Database.GetAppliedMigrationsAsync()).Should().BeEmpty("EnsureCreated never writes migration history");

        var adopted = await MigrationBaselineAdoption.TryAdoptBaselineAsync(db, NullLogger.Instance);

        adopted.Should().BeFalse("recording only the baseline would make the later migrations fail");
        (await db.Database.GetAppliedMigrationsAsync()).Should().BeEmpty();
    }

    [Fact(DisplayName = "An empty database is not adopted; Migrate() owns it")]
    public async Task Empty_database_is_left_to_migrate()
    {
        var options = await _fixture.CreateOptionsAsync();
        await using var db = new CardVaultDbContext(options);

        var adopted = await MigrationBaselineAdoption.TryAdoptBaselineAsync(db, NullLogger.Instance);

        adopted.Should().BeFalse("there is no schema to adopt");
        (await db.Database.GetAppliedMigrationsAsync()).Should().BeEmpty();

        await db.Database.MigrateAsync();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
    }
}
