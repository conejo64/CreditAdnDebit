using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BuildingBlocks.Outbox;
using CardVault.Api.Pci;
using CardVault.Api.Vault;
using CardVault.Infrastructure.Persistence;
using CardVault.Tests.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CardVault.Tests.Features.Vault;

/// <summary>Rotating to a key that is not configured is rejected before anything changes.</summary>
[Collection("WebApp")]
public sealed class VaultRotateUnknownKeyTests : IClassFixture<CardVaultWebApplicationFactory>
{
    private const string UnknownKey = "k-missing";

    private readonly CardVaultWebApplicationFactory _factory;

    public VaultRotateUnknownKeyTests(CardVaultWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Service_UnknownKey_ChangesNothing_AndTokenizationSurvivesARestart()
    {
        await using var db = TestDbContextFactory.Create();
        var svc = CreateService(db);
        await svc.TokenizeAsync(new TokenizeRequest("4111111111111111", "2912"), "actor", null, default);

        var rotate = () => svc.RotateActiveKeyAsync(UnknownKey, "actor", null, default);

        await rotate.Should().ThrowAsync<InvalidOperationException>();
        db.ChangeTracker.Clear();
        (await db.VaultSettings.SingleAsync()).ActiveKeyId.Should().Be("k1");
        (await db.OutboxMessages.CountAsync()).Should().Be(0);
        (await db.AuditEvents.CountAsync(x => x.EventType == "vault.key.rotated")).Should().Be(0);

        // A new service instance reads the stored key again, as a restarted process does.
        var afterRestart = () => CreateService(db).TokenizeAsync(new TokenizeRequest("4111111111111111", "2912"), "actor", null, default);
        await afterRestart.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Service_UnknownKeyOnAnEmptyDatabase_WritesNothing()
    {
        await using var db = TestDbContextFactory.Create();

        var rotate = () => CreateService(db).RotateActiveKeyAsync(UnknownKey, "actor", null, default);

        await rotate.Should().ThrowAsync<InvalidOperationException>();
        (await db.VaultSettings.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Endpoint_UnknownKey_AnswersBadRequest_AndKeepsTheActiveKey()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.GenerateJwt(roles: ["Admin"]));
        var before = await StoredActiveKeyAsync();

        var response = await client.PostAsync($"/api/vault/rotate-active-key?keyId={UnknownKey}", null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(UnknownKey);
        (await StoredActiveKeyAsync()).Should().Be(before);
        var tokenize = await client.PostAsJsonAsync("/api/tokens/tokenize", new { pan = "4111111111111111", expiryYyMm = "2912" });
        tokenize.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<string> StoredActiveKeyAsync()
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<VaultSettingsStore>().GetActiveKeyIdAsync(default);
    }

    private static TokenVaultService CreateService(CardVaultDbContext db)
    {
        var options = new VaultOptions
        {
            ActiveKeyId = "k1",
            Keys = new Dictionary<string, string>
            {
                ["k1"] = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray())
            }
        };
        var bus = new NullEventBus();
        return new TokenVaultService(db, new VaultCrypto(options), bus, new VaultSettingsStore(db, new VaultCrypto(options)), options, new PciOptions(), new PciAuditPublisher(bus));
    }

    private sealed class NullEventBus : IEventBus
    {
        public Task PublishAsync(string topic, string key, string payloadJson, CancellationToken ct) => Task.CompletedTask;
    }
}
