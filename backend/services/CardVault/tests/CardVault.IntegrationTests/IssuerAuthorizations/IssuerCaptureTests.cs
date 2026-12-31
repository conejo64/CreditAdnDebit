using System.Diagnostics;
using CardVault.Application.Contracts;
using CardVault.Domain;
using CardVault.Infrastructure.Persistence.Billing;
using CardVault.Infrastructure.Persistence.Switch;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CardVault.IntegrationTests.IssuerAuthorizations;

public sealed class IssuerCaptureTests(IssuerApi api) : IssuerTestBase(api)
{
    [Fact(DisplayName = "A capture reaches the ledger, accounting, the open statement and the customer")]
    public async Task Capture_has_every_effect_of_a_posted_purchase()
    {
        var (card, id) = await AuthorizedAsync(100m);
        var statementId = await SeedOpenStatementAsync(card.AccountId);

        (await CaptureAsync(id, Guid.NewGuid(), 60m)).Should().Be(Approved);

        await using var db = Api.OpenDb();
        var entry = await db.LedgerEntries.AsNoTracking().SingleAsync(x => x.AccountId == card.AccountId && x.Type == LedgerEntryType.Clearing);
        entry.Amount.Should().Be(60m);

        var reference = entry.Id.ToString("N");
        var accounting = await db.JournalEntries.AsNoTracking().Include(x => x.Lines).SingleAsync(x => x.SourceReference == reference);
        accounting.EventType.Should().Be("CLEARING_POSTED");
        accounting.Lines.Sum(x => x.DebitAmount).Should().Be(60m);
        accounting.Lines.Sum(x => x.CreditAmount).Should().Be(60m);

        var statement = await db.Statements.AsNoTracking().SingleAsync(x => x.Id == statementId);
        statement.Purchases.Should().Be(60m);
        statement.NewBalance.Should().Be(60m);

        (await db.CustomerNotifications.AsNoTracking().SingleAsync(x => x.AccountId == card.AccountId))
            .Should().BeEquivalentTo(new { CardId = card.CardId, Amount = 60m, CurrencyCode = "USD", MerchantName = "MERCHANT01" });

        (await db.TxnJournal.AsNoTracking().SingleAsync(x => x.AccountId == card.AccountId && x.Mti == "0200"))
            .Should().BeEquivalentTo(new { Network = "CARDVAULT", Stan = "000456", TxnType = SwitchTxnType.Clearing, Amount = 60m, LedgerEntryId = entry.Id, Status = "posted" });

        var credit = await CreditAsync(card.AccountId);
        credit.PostedBalance.Should().Be(60m);
        credit.ActiveHolds.Should().Be(40m);
    }

    [Fact(DisplayName = "Partial captures add up to the authorized amount and never above it")]
    public async Task Captures_never_exceed_the_authorized_amount()
    {
        var (card, id) = await AuthorizedAsync(100m);

        (await CaptureAsync(id, Guid.NewGuid(), 60m)).Should().Be(Approved);
        (await CaptureAsync(id, Guid.NewGuid(), 60m)).Should().Be(Declined("13"));
        (await CreditAsync(card.AccountId)).PostedBalance.Should().Be(60m);

        (await CaptureAsync(id, Guid.NewGuid(), 40m)).Should().Be(Approved);
        (await CaptureAsync(id, Guid.NewGuid(), 0.01m)).Should().Be(Declined("13"));

        (await HoldsAsync(card.AccountId)).Single().Status.Should().Be(HoldStatus.Captured);
        (await CreditAsync(card.AccountId)).PostedBalance.Should().Be(100m);
        await AssertConsistentAsync(card.AccountId);
    }

    [Fact(DisplayName = "Two captures of 60 at once on a hold of 100: only one is posted")]
    public async Task Concurrent_captures_respect_the_pending_amount()
    {
        for (var round = 0; round < 5; round++)
        {
            var (card, id) = await AuthorizedAsync(100m);

            var answers = await Task.WhenAll(CaptureAsync(id, Guid.NewGuid(), 60m), CaptureAsync(id, Guid.NewGuid(), 60m));

            answers.Should().BeEquivalentTo([Approved, Declined("13")]);
            await AssertConsistentAsync(card.AccountId);
        }
    }

    [Fact(DisplayName = "A repeated capture gets the stored result and posts nothing more")]
    public async Task Repeated_capture_has_one_effect()
    {
        var (card, id) = await AuthorizedAsync(100m);
        var operationId = Guid.NewGuid();

        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => CaptureAsync(id, operationId, 30m)));
        answers.Should().AllBeEquivalentTo(Approved);
        (await CaptureAsync(id, operationId, 30m)).Should().Be(Approved);

        (await CreditAsync(card.AccountId)).PostedBalance.Should().Be(30m);
        await using var db = Api.OpenDb();
        (await db.CustomerNotifications.CountAsync(x => x.AccountId == card.AccountId)).Should().Be(1);
    }

    [Fact(DisplayName = "A declined capture stays declined when it is repeated")]
    public async Task Declined_capture_is_final()
    {
        var id = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        (await CaptureAsync(id, operationId, 10m)).Should().Be(Declined("25"));
        var card = await Api.SeedCardAsync(100m);
        await AuthorizeAsync(id, Purchase(card.Token, 10m));

        (await CaptureAsync(id, operationId, 10m)).Should().Be(Declined("25"));

        (await CreditAsync(card.AccountId)).PostedBalance.Should().Be(0m);
    }

    [Fact(DisplayName = "An id used by another operation is a conflict and changes nothing")]
    public async Task Reused_id_is_a_conflict()
    {
        var (card, id) = await AuthorizedAsync(100m);
        var (_, otherId) = await AuthorizedAsync(100m);
        var operationId = Guid.NewGuid();
        await CaptureAsync(id, operationId, 10m);

        foreach (var reuse in new Func<Task>[]
                 {
                     () => CaptureAsync(id, operationId, 20m),
                     () => CaptureAsync(id, operationId, 10m, "000999"),
                     () => CaptureAsync(otherId, operationId, 10m),
                     () => ReverseAsync(id, operationId),
                     () => CaptureAsync(id, id, 10m),
                     () => ReverseAsync(id, otherId),
                     () => AuthorizeAsync(operationId, Purchase(card.Token, 10m))
                 })
        {
            (await Record.ExceptionAsync(reuse)).Should().BeOfType<IssuerOperationConflictException>();
        }

        (await CreditAsync(card.AccountId)).Should().BeEquivalentTo(new { PostedBalance = 10m, ActiveHolds = 90m });
        (await StoredAsync(operationId)).Should().BeNull();
    }

    [Theory(DisplayName = "A capture without an active hold is declined with 25 and posts nothing")]
    [InlineData("expired")]
    [InlineData("past expiry, not swept")]
    [InlineData("reversed")]
    [InlineData("voided")]
    [InlineData("declined")]
    public async Task Inactive_hold_is_not_captured(string state)
    {
        var (card, id) = await AuthorizedAsync(80m);
        switch (state)
        {
            case "expired":
                await PassExpiryAsync(card.AccountId);
                await ExpireAsync(DateTimeOffset.UtcNow);
                break;
            case "past expiry, not swept":
                await PassExpiryAsync(card.AccountId);
                break;
            case "reversed":
                await ReverseAsync(id, Guid.NewGuid());
                break;
            case "voided":
                await VoidAsync(id);
                break;
            case "declined":
                id = Guid.NewGuid();
                (await AuthorizeAsync(id, Purchase(card.Token, 80m))).Should().Be(Declined("51"));
                break;
        }

        (await CaptureAsync(id, Guid.NewGuid(), 10m)).Should().Be(Declined("25"));

        (await CreditAsync(card.AccountId)).PostedBalance.Should().Be(0m);
        await AssertConsistentAsync(card.AccountId);
    }

    [Fact(DisplayName = "Expiry races a capture: one of the two wins and nothing is lost")]
    public async Task Expiry_races_a_capture()
    {
        for (var round = 0; round < 10; round++)
        {
            var (card, id) = await AuthorizedAsync(100m);
            await using var blocker = await Api.LockAccountAsync(card.AccountId);

            // The sweep runs with a later clock, so the hold is due for it and still active for the capture.
            var expiry = ExpireAsync(DateTimeOffset.UtcNow.AddDays(30));
            var capture = CaptureAsync(id, Guid.NewGuid(), 60m);
            await Api.WaitForBlockedAsync(2, expiry, capture);
            await blocker.CommitAsync();
            await expiry;

            var captured = await capture == Approved;
            var hold = (await HoldsAsync(card.AccountId)).Single();
            hold.Status.Should().Be(HoldStatus.Expired);
            hold.CapturedAmount.Should().Be(captured ? 60m : 0m);
            await AssertConsistentAsync(card.AccountId);
        }
    }

    [Fact(DisplayName = "When a write of the capture fails nothing remains, and the same id can be sent again")]
    public async Task Failure_while_capturing_leaves_nothing()
    {
        var (card, id) = await AuthorizedAsync(100m);
        var operationId = Guid.NewGuid();
        await using (await FailInsertsAsync("TxnJournal", card.AccountId))
            (await Record.ExceptionAsync(() => CaptureAsync(id, operationId, 60m))).Should().BeOfType<DbUpdateException>();

        (await CreditAsync(card.AccountId)).Should().BeEquivalentTo(new { PostedBalance = 0m, ActiveHolds = 100m });
        await using var db = Api.OpenDb();
        (await db.IssuerAuthorizationOperations.AnyAsync(x => x.OperationId == operationId)).Should().BeFalse();

        (await CaptureAsync(id, operationId, 60m)).Should().Be(Approved);
        await AssertConsistentAsync(card.AccountId);
    }

    [Fact(DisplayName = "A failed statement or notification does not undo the capture")]
    public async Task Follow_ups_cannot_undo_the_capture()
    {
        var (card, id) = await AuthorizedAsync(100m);
        await using (await FailInsertsAsync("CustomerNotifications", card.AccountId))
            (await CaptureAsync(id, Guid.NewGuid(), 60m)).Should().Be(Approved);

        (await CreditAsync(card.AccountId)).PostedBalance.Should().Be(60m);
    }

    [Fact(DisplayName = "A broker that does not answer does not hold the capture")]
    public async Task Capture_does_not_wait_for_kafka()
    {
        var (card, id) = await AuthorizedAsync(100m);
        Api.Bus.Hangs = true;
        try
        {
            var watch = Stopwatch.StartNew();
            (await CaptureAsync(id, Guid.NewGuid(), 60m).WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(Approved);
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        }
        finally
        {
            Api.Bus.Hangs = false;
        }

        await using var db = Api.OpenDb();
        (await db.CustomerNotifications.CountAsync(x => x.AccountId == card.AccountId)).Should().Be(1);
    }

    private async Task<Guid> SeedOpenStatementAsync(Guid accountId)
    {
        await using var db = Api.OpenDb();
        var today = DateTime.UtcNow.Date;
        var statement = new StatementEntity
        {
            Id = Guid.NewGuid(), AccountId = accountId, CycleStart = today.AddDays(-10), CycleEnd = today.AddDays(10),
            StatementDate = today.AddDays(10), DueDate = today.AddDays(25), Status = StatementStatus.Open
        };
        db.Statements.Add(statement);
        await db.SaveChangesAsync();
        return statement.Id;
    }
}
