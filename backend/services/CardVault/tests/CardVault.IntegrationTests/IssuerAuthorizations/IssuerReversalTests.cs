using CardVault.Application.Contracts;
using CardVault.Infrastructure.Persistence.Billing;
using CardVault.Infrastructure.Persistence.Switch;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CardVault.IntegrationTests.IssuerAuthorizations;

public sealed class IssuerReversalTests(IssuerApi api) : IssuerTestBase(api)
{
    private static IssuerReversalDecision Released(decimal amount) => new("APPROVED", "00", amount);

    private static IssuerReversalDecision NotReleased(string code) => new("DECLINED", code, 0m);

    [Fact(DisplayName = "A reversal without captures releases the whole hold, once")]
    public async Task Full_reversal()
    {
        var (card, id) = await AuthorizedAsync(25.50m);
        var operationId = Guid.NewGuid();

        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ReverseAsync(id, operationId)));
        answers.Should().AllBeEquivalentTo(Released(25.50m));
        (await ReverseAsync(id, operationId)).Should().Be(Released(25.50m), "a repeated reversal returns the stored amount");
        (await ReverseAsync(id, Guid.NewGuid())).Should().Be(Released(0m), "the hold is already released");

        (await HoldsAsync(card.AccountId)).Single().Status.Should().Be(HoldStatus.Released);
        (await CreditAsync(card.AccountId)).AvailableCredit.Should().Be(100m);
        await AssertConsistentAsync(card.AccountId);

        await using var db = Api.OpenDb();
        (await db.TxnJournal.AsNoTracking().SingleAsync(x => x.AccountId == card.AccountId && x.Mti == "0400"))
            .Should().BeEquivalentTo(new { Network = "CARDVAULT", Stan = "000123", TxnType = SwitchTxnType.Reversal, Amount = 25.50m });
    }

    [Fact(DisplayName = "A reversal after a partial capture releases only the rest")]
    public async Task Reversal_after_partial_capture()
    {
        var (card, id) = await AuthorizedAsync(100m);
        await CaptureAsync(id, Guid.NewGuid(), 60m);

        (await ReverseAsync(id, Guid.NewGuid())).Should().Be(Released(40m));

        (await CreditAsync(card.AccountId)).Should().BeEquivalentTo(new { PostedBalance = 60m, ActiveHolds = 0m });
        await AssertConsistentAsync(card.AccountId);
    }

    [Fact(DisplayName = "A reversal after a full capture is declined with 12")]
    public async Task Reversal_after_full_capture()
    {
        var (card, id) = await AuthorizedAsync(100m);
        await CaptureAsync(id, Guid.NewGuid(), 100m);

        (await ReverseAsync(id, Guid.NewGuid())).Should().Be(NotReleased("12"));

        (await CreditAsync(card.AccountId)).PostedBalance.Should().Be(100m);
        await AssertConsistentAsync(card.AccountId);
    }

    [Fact(DisplayName = "A reversal after the expiry is accepted and releases nothing more")]
    public async Task Reversal_after_expiry()
    {
        var (card, id) = await AuthorizedAsync(100m);
        await PassExpiryAsync(card.AccountId);
        await ExpireAsync(DateTimeOffset.UtcNow);

        (await ReverseAsync(id, Guid.NewGuid())).Should().Be(Released(0m));

        (await HoldsAsync(card.AccountId)).Single().Status.Should().Be(HoldStatus.Expired);
        await AssertConsistentAsync(card.AccountId);
    }

    [Fact(DisplayName = "A reversal of an unknown or voided authorization is declined with 25")]
    public async Task Reversal_without_an_approved_authorization()
    {
        var (_, id) = await AuthorizedAsync(100m);
        await VoidAsync(id);

        (await ReverseAsync(id, Guid.NewGuid())).Should().Be(NotReleased("25"));
        (await ReverseAsync(Guid.NewGuid(), Guid.NewGuid())).Should().Be(NotReleased("25"));
    }

    [Fact(DisplayName = "A void that finds captures releases only the rest and raises an error")]
    public async Task Void_after_a_capture()
    {
        var (card, id) = await AuthorizedAsync(100m);
        await CaptureAsync(id, Guid.NewGuid(), 60m);

        await VoidAsync(id);

        (await CreditAsync(card.AccountId)).Should().BeEquivalentTo(new { PostedBalance = 60m, ActiveHolds = 0m });
        await AssertConsistentAsync(card.AccountId);
        Api.Logs.Entries.Should().ContainSingle(x => x.Level == LogLevel.Error && x.Message.Contains(id.ToString()));
    }
}
