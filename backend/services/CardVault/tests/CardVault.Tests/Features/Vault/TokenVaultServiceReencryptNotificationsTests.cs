using System.Security.Cryptography;
using BuildingBlocks.Outbox;
using CardVault.Api.Pci;
using CardVault.Api.Vault;
using CardVault.Infrastructure.Persistence;
using CardVault.Infrastructure.Persistence.Notifications;
using CardVault.Infrastructure.Persistence.Vault;
using CardVault.Tests.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CardVault.Tests.Features.Vault;

/// <summary>Notification destinations move to the active key together with cards.</summary>
public sealed class TokenVaultServiceReencryptNotificationsTests
{
    private const string Email = "ana@example.com";
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(NotificationDeliveryStatus.Pending)]
    [InlineData(NotificationDeliveryStatus.Sent)]
    [InlineData(NotificationDeliveryStatus.DeadLetter)]
    public async Task Destination_IsReadableAfterTheOldKeyIsRetired(NotificationDeliveryStatus status)
    {
        await using var db = await CreateDbAsync();
        AddDelivery(db, "k1", 0, status);
        await db.SaveChangesAsync();

        var result = await CreateService(db).ReEncryptBatchAsync(200, "actor", null, default);

        result.UpdatedCount.Should().Be(1);
        db.ChangeTracker.Clear();
        var stored = await db.CustomerNotificationDeliveries.SingleAsync();
        stored.Status.Should().Be(status);
        stored.DestinationKeyId.Should().Be("k2");
        Decrypt(CreateCrypto("k2", "k2"), stored).Should().Be(Email);
    }

    [Fact]
    public async Task CardsAndDestinations_ShareTheBatchLimit_UntilNothingIsLeft()
    {
        await using var db = await CreateDbAsync();
        AddCard(db, 0);
        AddCard(db, 1);
        AddDelivery(db, "k1", 2);
        AddDelivery(db, "k1", 3);
        await db.SaveChangesAsync();
        var svc = CreateService(db);

        var updated = new List<int>();
        for (var i = 0; i < 3; i++) updated.Add((await svc.ReEncryptBatchAsync(3, "actor", null, default)).UpdatedCount);

        updated.Should().Equal(3, 1, 0);
    }

    [Fact]
    public async Task UnreadableDestinations_AreLeftUnchanged_AndDoNotBlockTheRest()
    {
        await using var db = await CreateDbAsync();
        var retired = AddDelivery(db, "k0", 0);
        var corrupt = AddDelivery(db, "k1", 1);
        corrupt.DestinationTagB64 = Convert.ToBase64String(new byte[16]);
        var malformed = AddDelivery(db, "k1", 2);
        malformed.DestinationNonceB64 = "not base64";
        var legacy = AddDelivery(db, "k1", 3);
        legacy.DestinationKeyId = legacy.DestinationNonceB64 = legacy.DestinationCipherB64 = legacy.DestinationTagB64 = null;
        var readable = AddDelivery(db, "k1", 4);
        AddCard(db, 5);
        await db.SaveChangesAsync();
        var svc = CreateService(db);

        // A limit of two leaves room for a single destination, behind the unreadable ones.
        var result = await svc.ReEncryptBatchAsync(2, "actor", null, default);

        result.UpdatedCount.Should().Be(2);
        db.ChangeTracker.Clear();
        (await db.TokenVault.SingleAsync()).KeyId.Should().Be("k2");
        var stored = await db.CustomerNotificationDeliveries.ToDictionaryAsync(x => x.Id);
        stored[readable.Id].DestinationKeyId.Should().Be("k2");
        foreach (var unreadable in new[] { retired, corrupt, malformed, legacy })
        {
            stored[unreadable.Id].DestinationKeyId.Should().Be(unreadable.DestinationKeyId);
            stored[unreadable.Id].DestinationNonceB64.Should().Be(unreadable.DestinationNonceB64);
            stored[unreadable.Id].DestinationCipherB64.Should().Be(unreadable.DestinationCipherB64);
            stored[unreadable.Id].DestinationTagB64.Should().Be(unreadable.DestinationTagB64);
        }
        (await svc.ReEncryptBatchAsync(2, "actor", null, default)).UpdatedCount.Should().Be(0);
    }

    [Fact]
    public async Task Audit_CountsDestinations_WithoutTheirContent()
    {
        await using var db = await CreateDbAsync();
        AddDelivery(db, "k1", 0);
        await db.SaveChangesAsync();

        await CreateService(db).ReEncryptBatchAsync(200, "actor", "trace", default);

        var payloads = new[]
        {
            (await db.OutboxMessages.SingleAsync()).PayloadJson,
            (await db.AuditEvents.SingleAsync(x => x.EventType == "vault.reencrypt.batch")).PayloadJson
        };
        payloads.Should().OnlyContain(p => p.Contains("\"recordsAffected\":1") && !p.Contains(Email));
    }

    /// <summary>
    /// The batch reads a row under k1. Before it saves, another replica moves that row to k2 and this process
    /// goes back to k1. The stored key id must still match the stored ciphertext.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RollbackDuringABatch_KeepsTheKeyIdConsistentWithTheCiphertext(bool card)
    {
        var name = Guid.NewGuid().ToString("N");
        await using (var seed = TestDbContextFactory.Create(name))
        {
            seed.VaultSettings.Add(new VaultSettingsEntity { Id = Guid.NewGuid(), ActiveKeyId = "k2", UpdatedOn = Start });
            if (card) AddCard(seed, 0); else AddDelivery(seed, "k1", 0);
            await seed.SaveChangesAsync();
        }

        var options = CreateOptions("k2", "k1", "k2");
        var crypto = new VaultCrypto(options);
        var interleaved = false;
        await using (var db = TestDbContextFactory.CreateSecondContext(name))
        {
            db.ChangeTracker.Tracked += (_, e) =>
            {
                if (interleaved || e.Entry.Entity is not (TokenVaultEntryEntity or CustomerNotificationDeliveryEntity)) return;
                interleaved = true;
                using var other = TestDbContextFactory.CreateSecondContext(name);
                CreateService(other).ReEncryptBatchAsync(200, "other", null, default).GetAwaiter().GetResult();
                crypto.SetActiveKeyId("k1");
            };
            await CreateService(db, options, crypto).ReEncryptBatchAsync(200, "actor", null, default);
        }

        interleaved.Should().BeTrue();
        await using var check = TestDbContextFactory.CreateSecondContext(name);
        var reader = CreateCrypto("k2", "k1", "k2");
        if (card)
        {
            var e = await check.TokenVault.SingleAsync();
            reader.DecryptFromParts<TokenVaultService.SensitiveCardPayload>(e.KeyId, e.NonceB64, e.CiphertextB64, e.TagB64)
                .Pan.Should().Be("4111111111111111");
        }
        else
        {
            Decrypt(reader, await check.CustomerNotificationDeliveries.SingleAsync()).Should().Be(Email);
        }
    }

    private static async Task<CardVaultDbContext> CreateDbAsync()
    {
        var db = TestDbContextFactory.Create();
        db.VaultSettings.Add(new VaultSettingsEntity { Id = Guid.NewGuid(), ActiveKeyId = "k2", UpdatedOn = Start });
        await db.SaveChangesAsync();
        return db;
    }

    private static CustomerNotificationDeliveryEntity AddDelivery(
        CardVaultDbContext db, string keyId, int order, NotificationDeliveryStatus status = NotificationDeliveryStatus.Pending)
    {
        var parts = CreateCrypto(keyId, keyId).EncryptToParts(Email);
        var delivery = new CustomerNotificationDeliveryEntity
        {
            Id = Guid.NewGuid(),
            NotificationId = Guid.NewGuid(),
            Channel = NotificationChannel.Email,
            DestinationMasked = "a***@example.com",
            DestinationHash = "hash",
            Status = status,
            DestinationKeyId = parts.keyId,
            DestinationNonceB64 = parts.nonceB64,
            DestinationCipherB64 = parts.cipherB64,
            DestinationTagB64 = parts.tagB64,
            CreatedOn = Start.AddMinutes(order)
        };
        db.CustomerNotificationDeliveries.Add(delivery);
        return delivery;
    }

    private static void AddCard(CardVaultDbContext db, int order)
    {
        var parts = CreateCrypto("k1", "k1").EncryptToParts(new TokenVaultService.SensitiveCardPayload("4111111111111111", "2912"));
        db.TokenVault.Add(new TokenVaultEntryEntity
        {
            Id = Guid.NewGuid(),
            Token = $"tok_{order}",
            KeyId = parts.keyId,
            NonceB64 = parts.nonceB64,
            CiphertextB64 = parts.cipherB64,
            TagB64 = parts.tagB64,
            MaskedPan = "411111******1111",
            Bin = "411111",
            CreatedOn = Start.AddMinutes(order)
        });
    }

    private static string Decrypt(VaultCrypto crypto, CustomerNotificationDeliveryEntity d) =>
        crypto.DecryptFromParts<string>(d.DestinationKeyId!, d.DestinationNonceB64!, d.DestinationCipherB64!, d.DestinationTagB64!);

    private static VaultCrypto CreateCrypto(string active, params string[] keys) => new(CreateOptions(active, keys));

    private static VaultOptions CreateOptions(string active, params string[] keys) => new()
    {
        ActiveKeyId = active,
        Keys = keys.ToDictionary(k => k, k => Convert.ToBase64String(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(k))))
    };

    private static TokenVaultService CreateService(CardVaultDbContext db)
    {
        var options = CreateOptions("k2", "k1", "k2");
        return CreateService(db, options, new VaultCrypto(options));
    }

    private static TokenVaultService CreateService(CardVaultDbContext db, VaultOptions options, VaultCrypto crypto)
    {
        var bus = new NullEventBus();
        return new TokenVaultService(db, crypto, bus, new VaultSettingsStore(db, crypto), options, new PciOptions(), new PciAuditPublisher(bus));
    }

    private sealed class NullEventBus : IEventBus
    {
        public Task PublishAsync(string topic, string key, string payloadJson, CancellationToken ct) => Task.CompletedTask;
    }
}
