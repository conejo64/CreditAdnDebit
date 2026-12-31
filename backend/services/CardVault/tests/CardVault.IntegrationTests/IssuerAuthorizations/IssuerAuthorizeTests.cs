using CardVault.Application.Contracts;
using CardVault.Domain;
using CardVault.Infrastructure.Persistence.Billing;
using CardVault.Infrastructure.Persistence.Issuer;
using CardVault.Infrastructure.Persistence.Switch;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CardVault.IntegrationTests.IssuerAuthorizations;

public sealed class IssuerAuthorizeTests(IssuerApi api) : IssuerTestBase(api)
{
    private const int Rounds = 5;

    [Fact(DisplayName = "An approval stores one hold and one journal row, reduces credit and posts nothing")]
    public async Task Approval_places_a_hold()
    {
        var card = await Api.SeedCardAsync(100m);
        var id = Guid.NewGuid();

        (await AuthorizeAsync(id, Purchase(card.Token, 25.50m))).Should().Be(Approved);

        var hold = (await HoldsAsync(card.AccountId)).Should().ContainSingle().Subject;
        hold.Amount.Should().Be(25.50m);
        hold.Status.Should().Be(HoldStatus.Active);
        hold.Network.Should().Be("CARDVAULT");

        await using var db = Api.OpenDb();
        var journal = await db.TxnJournal.AsNoTracking().SingleAsync(x => x.AccountId == card.AccountId);
        journal.Should().BeEquivalentTo(new { Network = "CARDVAULT", Mti = "0100", Stan = "000123", TxnType = SwitchTxnType.Authorization, Amount = 25.50m, Status = "posted" });
        journal.Rrn.Should().HaveLength(12).And.Be(hold.Rrn);

        (await StoredAsync(id)).Should().BeEquivalentTo(new { AccountId = card.AccountId, CardId = card.CardId, HoldId = hold.Id, Amount = 25.50m, Status = IssuerAuthorizationStatus.Approved });

        var credit = await CreditAsync(card.AccountId);
        credit.AvailableCredit.Should().Be(74.50m);
        credit.PostedBalance.Should().Be(0m);
    }

    [Fact(DisplayName = "Two purchases of 80 on 100 available: one is approved and the other declined with 51")]
    public async Task Two_purchases_compete_for_the_same_credit()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var card = await Api.SeedCardAsync(100m);

            var answers = await Task.WhenAll(
                AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 80m, "000001")),
                AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 80m, "000002")));

            answers.Should().BeEquivalentTo([Approved, Declined("51")]);
            (await HoldsAsync(card.AccountId)).Should().ContainSingle();
        }
    }

    [Theory(DisplayName = "An unknown token, or a card of another BIN, is declined with 14")]
    [InlineData(false, IssuerApi.Bin)]
    [InlineData(true, "459999")]
    public async Task Unknown_card_is_declined(bool knownToken, string bin)
    {
        var card = await Api.SeedCardAsync();
        var id = Guid.NewGuid();

        (await AuthorizeAsync(id, Purchase(knownToken ? card.Token : "tok_unknown", 10m, bin: bin))).Should().Be(Declined("14"));

        (await HoldsAsync(card.AccountId)).Should().BeEmpty();
        (await StoredAsync(id)).Should().BeEquivalentTo(new { AccountId = (Guid?)null, HoldId = (Guid?)null, Status = IssuerAuthorizationStatus.Declined });
    }

    [Fact(DisplayName = "A blocked merchant category or country is declined without a hold")]
    public async Task Blocked_merchant_or_country_is_declined()
    {
        await using (var db = Api.OpenDb())
        {
            db.MccRules.Add(new MccRuleEntity { Id = Guid.NewGuid(), Mcc = "7995", IsBlocked = true });
            db.AntifraudRules.Add(new AntifraudRuleEntity { Id = Guid.NewGuid(), Type = AntifraudRuleType.BlockCountry, TargetValue = "KP", CreatedOn = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        var card = await Api.SeedCardAsync();

        (await AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 10m, mcc: "7995"))).Should().Be(Declined("62"));
        (await AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 10m, country: "KP"))).Should().Be(Declined("62"));
        (await AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 10m, country: "kp"))).Should().Be(Declined("62"), "the case of the code must not skip the rule");

        (await HoldsAsync(card.AccountId)).Should().BeEmpty();
        (await CreditAsync(card.AccountId)).AvailableCredit.Should().Be(100m);
    }

    [Fact(DisplayName = "The existing card state rules apply")]
    public async Task Blocked_card_is_declined()
    {
        var card = await Api.SeedCardAsync(customize: x => x.Status = CardStatus.Blocked);

        (await AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 10m))).Should().Be(Declined("62"));
    }

    [Fact(DisplayName = "Two authorizations that share the STAN are decided by the rules and have their own holds")]
    public async Task Same_stan_is_not_a_repetition()
    {
        var card = await Api.SeedCardAsync(100m);

        (await AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 40m, "000777"))).Should().Be(Approved);
        (await AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 40m, "000777"))).Should().Be(Approved);
        (await AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 40m, "000777"))).Should().Be(Declined("51"));

        (await HoldsAsync(card.AccountId)).Should().HaveCount(2);
    }

    [Fact(DisplayName = "Approved and declined attempts both count for the velocity rules")]
    public async Task Attempts_count_for_velocity()
    {
        var card = await Api.SeedCardAsync(100m, policy: new CreditPolicyEntity());
        await using (var db = Api.OpenDb())
        {
            db.VelocityRules.Add(new VelocityRuleEntity { Id = Guid.NewGuid(), ProductCode = card.ProductCode, WindowMinutes = 60, MaxCount = 2, MaxAmount = 100000m });
            await db.SaveChangesAsync();
        }

        (await AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 10m))).Should().Be(Approved);
        (await AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 500m))).Should().Be(Declined("51"));
        (await AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 10m))).Should().Be(Declined("65"));
    }

    [Fact(DisplayName = "An approval within the over-limit buffer records the over-limit use")]
    public async Task Overlimit_use_is_recorded()
    {
        var card = await Api.SeedCardAsync(100m, policy: new CreditPolicyEntity { AllowOverlimit = true, OverlimitBufferAmount = 20m });

        (await AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 110m))).Should().Be(Approved);

        var hold = (await HoldsAsync(card.AccountId)).Should().ContainSingle().Subject;
        await using var db = Api.OpenDb();
        (await db.OverlimitEvents.AsNoTracking().SingleAsync(x => x.AccountId == card.AccountId))
            .Should().BeEquivalentTo(new { HoldId = hold.Id, ApprovedAmount = 110m, AvailableCreditBefore = 100m, OverlimitAmount = 10m });
    }

    [Theory(DisplayName = "When a write fails nothing remains, and the same id can be sent again")]
    [InlineData("raise_exception")]
    [InlineData("unique_violation")]
    public async Task Failure_while_storing_leaves_nothing(string error)
    {
        var card = await Api.SeedCardAsync();
        var id = Guid.NewGuid();
        var name = $"fail_{Guid.NewGuid():N}";
        await using var db = Api.OpenDb();
        // The journal is the last write of the transaction.
#pragma warning disable EF1002 // Every value is generated by the test.
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE FUNCTION {name}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW."AccountId" = '{card.AccountId}' THEN RAISE {error} USING MESSAGE = 'test', CONSTRAINT = 'IX_Other'; END IF;
              RETURN NEW;
            END $$;
            CREATE TRIGGER {name} BEFORE INSERT ON "TxnJournal" FOR EACH ROW EXECUTE FUNCTION {name}();
            """);

        var failure = await Record.ExceptionAsync(() => AuthorizeAsync(id, Purchase(card.Token, 10m)));

        failure.Should().BeOfType<DbUpdateException>("only a repeated id is a duplicate");
        (await StoredAsync(id)).Should().BeNull();
        (await HoldsAsync(card.AccountId)).Should().BeEmpty();
        (await db.LedgerEntries.AnyAsync(x => x.AccountId == card.AccountId)).Should().BeFalse();
        (await db.TxnJournal.AnyAsync(x => x.AccountId == card.AccountId)).Should().BeFalse();

        await db.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name} ON \"TxnJournal\"");
#pragma warning restore EF1002
        (await AuthorizeAsync(id, Purchase(card.Token, 10m))).Should().Be(Approved);
    }

    [Fact(DisplayName = "The same authorization twice at once gets one result and one hold")]
    public async Task Concurrent_duplicates_have_one_effect()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var card = await Api.SeedCardAsync(100m);
            var id = Guid.NewGuid();

            var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => AuthorizeAsync(id, Purchase(card.Token, 80m))));

            answers.Should().AllBeEquivalentTo(Approved);
            (await HoldsAsync(card.AccountId)).Should().ContainSingle();
        }
    }

    [Fact(DisplayName = "A declined authorization stays declined after credit is freed")]
    public async Task Decline_is_final()
    {
        var card = await Api.SeedCardAsync(100m);
        var id = Guid.NewGuid();
        (await AuthorizeAsync(id, Purchase(card.Token, 150m))).Should().Be(Declined("51"));
        await using (var db = Api.OpenDb())
            await db.Accounts.Where(x => x.Id == card.AccountId).ExecuteUpdateAsync(x => x.SetProperty(a => a.CreditLimit, 1000m));

        (await AuthorizeAsync(id, Purchase(card.Token, 150m))).Should().Be(Declined("51"));

        (await HoldsAsync(card.AccountId)).Should().BeEmpty();
    }

    [Fact(DisplayName = "An id reused with another amount or card is a conflict and changes nothing")]
    public async Task Reused_id_is_a_conflict()
    {
        var card = await Api.SeedCardAsync(100m);
        var other = await Api.SeedCardAsync(100m);
        var id = Guid.NewGuid();
        (await AuthorizeAsync(id, Purchase(card.Token, 10m))).Should().Be(Approved);

        (await Record.ExceptionAsync(() => AuthorizeAsync(id, Purchase(card.Token, 20m)))).Should().BeOfType<IssuerOperationConflictException>();
        (await Record.ExceptionAsync(() => AuthorizeAsync(id, Purchase(other.Token, 10m)))).Should().BeOfType<IssuerOperationConflictException>();

        (await HoldsAsync(card.AccountId)).Should().ContainSingle().Which.Amount.Should().Be(10m);
        (await HoldsAsync(other.AccountId)).Should().BeEmpty();
    }

    [Fact(DisplayName = "The card token is stored nowhere but on the card")]
    public async Task Token_is_not_audited()
    {
        var card = await Api.SeedCardAsync(100m, policy: new CreditPolicyEntity { AllowOverlimit = true, OverlimitBufferAmount = 20m });
        var id = Guid.NewGuid();
        await AuthorizeAsync(id, Purchase(card.Token, 110m));
        await AuthorizeAsync(Guid.NewGuid(), Purchase(card.Token, 110m));
        await VoidAsync(id);

        await using var db = Api.OpenDb();
        var audits = await db.AuditEvents.AsNoTracking().Where(x => x.PayloadJson.Contains(card.AccountId.ToString())).ToListAsync();
        audits.Select(x => x.EventType).Should().Contain(["holds.auth.approved", "risk.auth.declined", "holds.auth.released"]);
        (await db.AuditEvents.AnyAsync(x => x.PayloadJson.Contains(card.Token))).Should().BeFalse();
        (await db.OutboxMessages.AnyAsync(x => x.PayloadJson.Contains(card.Token))).Should().BeFalse();
    }
}
