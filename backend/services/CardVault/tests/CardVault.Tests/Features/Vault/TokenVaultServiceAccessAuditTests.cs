using System.Text.Json;
using BuildingBlocks.Outbox;
using CardVault.Api.Pci;
using CardVault.Api.Vault;
using CardVault.Infrastructure.Persistence;
using CardVault.Infrastructure.Persistence.Audit;
using CardVault.Infrastructure.Persistence.Vault;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CardVault.Tests.Features.Vault;

/// <summary>
/// Every successful vault operation leaves one event in CardVault's own audit log, saved together
/// with the operation, and never carries the PAN, the expiry date or key material.
/// </summary>
public sealed class TokenVaultServiceAccessAuditTests
{
    private const string Pan = "4111111111111111";
    private const string Expiry = "2912";
    private const string Actor = "operator@test.local";
    private static readonly string FirstTestKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
    private static readonly string SecondTestKey = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray());

    [Fact]
    public async Task Tokenize_StoresOneVaultEvent_WithoutCardData()
    {
        await using var db = CreateDb();

        var res = await CreateService(db).TokenizeAsync(new TokenizeRequest(Pan, Expiry), Actor, "trace-1", default);

        var e = (await VaultEventsAsync(db)).Should().ContainSingle().Subject;
        e.EventType.Should().Be("vault.tokenize");
        e.TraceId.Should().Be("trace-1");
        Text(e, "actor").Should().Be(Actor);
        Text(e, "token").Should().Be(res.Token);
        Text(e, "maskedPan").Should().Be(res.MaskedPan);
        AssertNoSensitiveData(e);
    }

    [Fact]
    public async Task Detokenize_StoresWhoReadWhichCard_WithoutCardData()
    {
        await using var db = CreateDb();
        var svc = CreateService(db);
        var tokenized = await svc.TokenizeAsync(new TokenizeRequest(Pan, Expiry), "someone-else", null, default);

        var res = await svc.DetokenizeAsync(tokenized.Token, Actor, "trace-2", default);

        res.Pan.Should().Be(Pan);
        var e = (await VaultEventsAsync(db)).Where(x => x.EventType == "vault.detokenize").Should().ContainSingle().Subject;
        e.TraceId.Should().Be("trace-2");
        Text(e, "actor").Should().Be(Actor);
        Text(e, "token").Should().Be(tokenized.Token);
        Text(e, "maskedPan").Should().Be(tokenized.MaskedPan);
        AssertNoSensitiveData(e);
    }

    [Fact]
    public async Task Detokenize_WhenTheAuditEventCannotBeStored_DoesNotReturnTheCard()
    {
        var name = Guid.NewGuid().ToString();
        await using var seed = CreateDb(name);
        var tokenized = await CreateService(seed).TokenizeAsync(new TokenizeRequest(Pan, Expiry), Actor, null, default);
        await using var db = CreateDb(name, new RejectAuditEvents());

        var act = () => CreateService(db).DetokenizeAsync(tokenized.Token, Actor, null, default);

        await act.Should().ThrowAsync<DbUpdateException>();
        await using var check = CreateDb(name);
        (await check.TokenVault.SingleAsync()).LastAccessedOn.Should().BeNull();
    }

    [Fact]
    public async Task Detokenize_UnknownToken_StoresNoEvent()
    {
        await using var db = CreateDb();

        var act = () => CreateService(db).DetokenizeAsync("tok_missing", Actor, null, default);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await VaultEventsAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task RotateActiveKey_StoresOneVaultEvent()
    {
        await using var db = CreateDb();

        await CreateService(db).RotateActiveKeyAsync("k2", Actor, "trace-3", default);

        var e = (await VaultEventsAsync(db)).Should().ContainSingle().Subject;
        e.EventType.Should().Be("vault.key.rotated");
        Text(e, "actor").Should().Be(Actor);
        Text(e, "keyId").Should().Be("k2");
        AssertNoSensitiveData(e);
    }

    [Fact]
    public async Task ReEncryptBatch_StoresOneEventPerBatchThatUpdates_AndNoneOtherwise()
    {
        await using var db = CreateDb();
        var svc = CreateService(db);
        await svc.TokenizeAsync(new TokenizeRequest(Pan, Expiry), Actor, null, default);
        await svc.RotateActiveKeyAsync("k2", Actor, null, default);

        await svc.ReEncryptBatchAsync(10, Actor, "trace-4", default);
        await svc.ReEncryptBatchAsync(10, Actor, "trace-5", default);

        var e = (await VaultEventsAsync(db)).Where(x => x.EventType == "vault.reencrypt.batch").Should().ContainSingle().Subject;
        e.TraceId.Should().Be("trace-4");
        Text(e, "actor").Should().Be(Actor);
        JsonDocument.Parse(e.PayloadJson).RootElement.GetProperty("recordsAffected").GetInt32().Should().Be(1);
        AssertNoSensitiveData(e);
    }

    private static Task<List<AuditEventEntity>> VaultEventsAsync(CardVaultDbContext db) =>
        db.AuditEvents.AsNoTracking().Where(x => x.EventType.StartsWith("vault.")).ToListAsync();

    private static string? Text(AuditEventEntity e, string property) =>
        JsonDocument.Parse(e.PayloadJson).RootElement.GetProperty(property).GetString();

    private static void AssertNoSensitiveData(AuditEventEntity e)
    {
        e.PayloadJson.Should().NotContain(Pan).And.NotContain(FirstTestKey).And.NotContain(SecondTestKey).And.NotContain($"\"{Expiry}\"");
        e.PayloadJson.ToLowerInvariant().Should().NotContain("expiry");
    }

    private static CardVaultDbContext CreateDb(string? name = null, IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<CardVaultDbContext>().UseInMemoryDatabase(name ?? Guid.NewGuid().ToString());
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new CardVaultDbContext(options.Options);
    }

    private static TokenVaultService CreateService(CardVaultDbContext db)
    {
        var options = new VaultOptions
        {
            ActiveKeyId = "k1",
            Keys = new Dictionary<string, string>
            {
                ["k1"] = FirstTestKey,
                ["k2"] = SecondTestKey
            }
        };
        var bus = new NullEventBus();
        return new TokenVaultService(db, new VaultCrypto(options), bus, new VaultSettingsStore(db, new VaultCrypto(options)), options, new PciOptions(), new PciAuditPublisher(bus));
    }

    private sealed class RejectAuditEvents : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AuditEventEntity>().Any(x => x.State == EntityState.Added))
                throw new DbUpdateException("audit store unavailable");
            return base.SavingChangesAsync(eventData, result, ct);
        }
    }

    private sealed class NullEventBus : IEventBus
    {
        public Task PublishAsync(string topic, string key, string payloadJson, CancellationToken ct) => Task.CompletedTask;
    }
}
