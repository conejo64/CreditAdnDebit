using CardVault.Application.Contracts;
using CardVault.Infrastructure.Persistence.Billing;
using CardVault.Infrastructure.Persistence.Issuer;
using CardVault.Infrastructure.Persistence.Switch;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CardVault.IntegrationTests.IssuerAuthorizations;

public sealed class IssuerVoidTests(IssuerApi api) : IssuerTestBase(api)
{
    private static readonly IssuerVoidResult Voided = new("VOIDED");

    [Fact(DisplayName = "A void after the approval releases the hold, once")]
    public async Task Void_after_approval_releases_the_hold()
    {
        var card = await Api.SeedCardAsync(100m);
        var id = Guid.NewGuid();
        await AuthorizeAsync(id, Purchase(card.Token, 25.50m));

        (await VoidAsync(id)).Should().Be(Voided);
        (await VoidAsync(id)).Should().Be(Voided);

        (await HoldsAsync(card.AccountId)).Should().ContainSingle().Which.Status.Should().Be(HoldStatus.Released);
        (await CreditAsync(card.AccountId)).AvailableCredit.Should().Be(100m);
        (await StoredAsync(id))!.Status.Should().Be(IssuerAuthorizationStatus.Voided);
        await AssertConsistentAsync(card.AccountId);

        await using var db = Api.OpenDb();
        (await db.TxnJournal.AsNoTracking().SingleAsync(x => x.AccountId == card.AccountId && x.Mti == "0400"))
            .Should().BeEquivalentTo(new { Network = "CARDVAULT", Stan = "000123", TxnType = SwitchTxnType.Reversal, Amount = 25.50m });

        (await AuthorizeAsync(id, Purchase(card.Token, 25.50m))).Should().Be(Declined("25"), "a voided approval is never returned as approved");
    }

    [Fact(DisplayName = "An authorization that arrives after its void is declined without a hold")]
    public async Task Void_arrives_first()
    {
        var card = await Api.SeedCardAsync(100m);
        var id = Guid.NewGuid();

        (await VoidAsync(id)).Should().Be(Voided);
        (await AuthorizeAsync(id, Purchase(card.Token, 10m))).Should().Be(Declined("25"));

        (await HoldsAsync(card.AccountId)).Should().BeEmpty();
        (await StoredAsync(id))!.Status.Should().Be(IssuerAuthorizationStatus.Voided);
        await using var db = Api.OpenDb();
        (await db.TxnJournal.AnyAsync(x => x.AccountId == card.AccountId)).Should().BeFalse();
    }

    [Fact(DisplayName = "A void of a declined authorization keeps the decline")]
    public async Task Void_of_a_decline_keeps_it()
    {
        var card = await Api.SeedCardAsync(100m);
        var id = Guid.NewGuid();
        await AuthorizeAsync(id, Purchase(card.Token, 150m));

        (await VoidAsync(id)).Should().Be(Voided);

        (await AuthorizeAsync(id, Purchase(card.Token, 150m))).Should().Be(Declined("51"));
    }

    [Fact(DisplayName = "Crossing, authorization first: the void waits for it and releases its hold")]
    public async Task Void_waits_for_an_authorization_in_progress()
    {
        var card = await Api.SeedCardAsync(100m);
        var id = Guid.NewGuid();

        // The authorization stops after storing its id, when it reads the holds.
        await using var blocker = await Api.BeginAsync();
        await blocker.Db.Database.ExecuteSqlRawAsync("LOCK TABLE \"AuthorizationHolds\" IN ACCESS EXCLUSIVE MODE");
        var authorize = AuthorizeAsync(id, Purchase(card.Token, 10m));
        await Api.WaitForBlockedAsync(1, authorize);
        var @void = VoidAsync(id);
        await Api.WaitForBlockedAsync(2, authorize, @void);
        await blocker.CommitAsync();

        (await authorize).Should().Be(Approved);
        (await @void).Should().Be(Voided);
        (await HoldsAsync(card.AccountId)).Should().ContainSingle().Which.Status.Should().Be(HoldStatus.Released);
        await AssertConsistentAsync(card.AccountId);
    }

    [Fact(DisplayName = "Crossing, void first: the authorization waits for it and is declined")]
    public async Task Authorization_waits_for_a_void_in_progress()
    {
        var card = await Api.SeedCardAsync(100m);
        var id = Guid.NewGuid();

        await using var @void = await Api.BeginAsync();
        @void.Db.IssuerAuthorizations.Add(new IssuerAuthorizationEntity
        {
            Id = id, Status = IssuerAuthorizationStatus.Voided, ResponseCode = "25", CreatedOn = DateTimeOffset.UtcNow, VoidedOn = DateTimeOffset.UtcNow
        });
        await @void.Db.SaveChangesAsync();
        var authorize = AuthorizeAsync(id, Purchase(card.Token, 10m));
        await Api.WaitForBlockedAsync(1, authorize);
        await @void.CommitAsync();

        (await authorize).Should().Be(Declined("25"));
        (await HoldsAsync(card.AccountId)).Should().BeEmpty();
    }

    [Fact(DisplayName = "Void and authorization at the same time never leave an active hold")]
    public async Task Void_and_authorization_at_once()
    {
        for (var round = 0; round < 20; round++)
        {
            var card = await Api.SeedCardAsync(100m);
            var id = Guid.NewGuid();

            var authorize = Task.Run(() => AuthorizeAsync(id, Purchase(card.Token, 10m)));
            var @void = Task.Run(async () =>
            {
                await Task.Delay(round);
                return await VoidAsync(id);
            });
            await Task.WhenAll(authorize, @void);

            (await CreditAsync(card.AccountId)).ActiveHolds.Should().Be(0m);
            (await StoredAsync(id))!.Status.Should().Be(IssuerAuthorizationStatus.Voided);
            await AssertConsistentAsync(card.AccountId);
        }
    }
}
