using CardVault.Api.Vault;
using CardVault.Infrastructure.Persistence;
using CardVault.Infrastructure.Persistence.Vault;
using CardVault.Tests.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CardVault.Tests.Features.Vault;

/// <summary>A new vault starts with the configured key; a stored key wins over configuration.</summary>
public sealed class VaultFirstStartActiveKeyTests
{
    [Theory]
    [InlineData("k3", "k3")]
    [InlineData("k3", "k1", "k3")]
    [InlineData("", "k3")]
    public async Task EmptyDatabase_StoresAndUsesTheConfiguredKey(string configuredActive, params string[] keys)
    {
        await using var db = TestDbContextFactory.Create();

        var crypto = await StartAsync(db, configuredActive, keys);

        (await db.VaultSettings.SingleAsync()).ActiveKeyId.Should().Be("k3");
        crypto.EncryptToParts("probe").keyId.Should().Be("k3");
    }

    [Fact]
    public async Task EmptyDatabase_UnknownConfiguredKey_StoresNothing_SoCorrectingTheConfigurationIsEnough()
    {
        await using var db = TestDbContextFactory.Create();

        var start = () => StartAsync(db, "k-missing", "k3");

        (await start.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*k-missing*");
        (await db.VaultSettings.CountAsync()).Should().Be(0);

        var crypto = await StartAsync(db, "k3", "k3");
        crypto.ActiveKeyId.Should().Be("k3");
    }

    [Fact]
    public async Task EmptyDatabase_LegacyPrimaryKey_StoresItsId()
    {
        await using var db = TestDbContextFactory.Create();

        await StartAsync(db, new VaultOptions { PrimaryKeyId = "legacy", PrimaryKeyB64 = Key('x') });

        (await db.VaultSettings.SingleAsync()).ActiveKeyId.Should().Be("legacy");
    }

    [Fact]
    public async Task StoredKey_WinsOverConfiguration()
    {
        await using var db = TestDbContextFactory.Create();
        db.VaultSettings.Add(new VaultSettingsEntity { Id = Guid.NewGuid(), ActiveKeyId = "k1", UpdatedOn = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        var crypto = await StartAsync(db, "k3", "k1", "k3");

        crypto.ActiveKeyId.Should().Be("k1");
        (await db.VaultSettings.SingleAsync()).ActiveKeyId.Should().Be("k1");
    }

    private static Task<VaultCrypto> StartAsync(CardVaultDbContext db, string activeKeyId, params string[] keys) =>
        StartAsync(db, new VaultOptions { ActiveKeyId = activeKeyId, Keys = keys.ToDictionary(k => k, k => Key(k[^1])) });

    /// <summary>Runs the real startup service with a fresh configuration, as a new process does.</summary>
    private static async Task<VaultCrypto> StartAsync(CardVaultDbContext db, VaultOptions options)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton(options);
        services.AddSingleton<VaultCrypto>();
        services.AddScoped<VaultSettingsStore>();
        var provider = services.BuildServiceProvider();

        await new VaultStartupInitializer(NullLogger<VaultStartupInitializer>.Instance, provider).StartAsync(default);
        return provider.GetRequiredService<VaultCrypto>();
    }

    private static string Key(char fill) => Convert.ToBase64String(Enumerable.Repeat((byte)fill, 32).ToArray());
}
