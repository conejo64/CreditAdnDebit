using CardVault.Application.Services;
using CardVault.Domain;
using CardVault.Infrastructure.Persistence;
using CardVault.Infrastructure.Persistence.Billing;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CardVault.IntegrationTests.IssuerAuthorizations;

/// <summary>
/// Expiry and the capture and release used by the switch events take the account lock and read the hold
/// after it. Each test keeps another operation open on the same hold, so the order is not a matter of luck.
/// </summary>
public sealed class HoldLockTests(IssuerApi api) : IssuerTestBase(api)
{
    private const string Rrn = "RRN000000001";
    private const string Stan = "000321";

    [Fact(DisplayName = "Expiry that waits for a partial capture releases only the rest")]
    public async Task Expiry_does_not_overwrite_a_capture()
    {
        var accountId = await PlaceHoldAsync(100m);
        await PassExpiryAsync(accountId);
        await using var capture = await CaptureInProgressAsync(accountId, 60m);

        var expiry = ExpireAsync(DateTimeOffset.UtcNow);
        await Api.WaitForBlockedAsync(1, expiry);
        await capture.CommitAsync();
        await expiry;

        var hold = (await HoldsAsync(accountId)).Single();
        hold.Status.Should().Be(HoldStatus.Expired);
        hold.CapturedAmount.Should().Be(60m);
        await AssertConsistentAsync(accountId);
    }

    [Fact(DisplayName = "A capture that waits for the expiry posts nothing")]
    public async Task Capture_does_not_overwrite_an_expiry()
    {
        var accountId = await PlaceHoldAsync(100m);
        await using var expiry = await Api.LockAccountAsync(accountId);
        await ReleaseInProgressAsync(expiry.Db, accountId);

        var capture = Api.CallAsync<HoldService, AuthorizationHoldEntity?>(x =>
            x.CaptureAsync(accountId, "VISA", "0200", Stan, Rrn, null, 100m, DateTimeOffset.UtcNow, CancellationToken.None));
        await Api.WaitForBlockedAsync(1, capture);
        await expiry.CommitAsync();

        (await capture)!.Status.Should().Be(HoldStatus.Expired);
        (await CreditAsync(accountId)).PostedBalance.Should().Be(0m);
        await AssertConsistentAsync(accountId);
    }

    [Fact(DisplayName = "A release that waits for a partial capture releases only the rest")]
    public async Task Release_does_not_overwrite_a_capture()
    {
        var accountId = await PlaceHoldAsync(100m);
        await using var capture = await CaptureInProgressAsync(accountId, 60m);

        var release = Api.CallAsync<HoldService, AuthorizationHoldEntity?>(x =>
            x.ReleaseAsync(accountId, "VISA", "0400", Stan, Rrn, null, DateTimeOffset.UtcNow, CancellationToken.None));
        await Api.WaitForBlockedAsync(1, release);
        await capture.CommitAsync();

        (await release)!.Status.Should().Be(HoldStatus.Released);
        await AssertConsistentAsync(accountId);
    }

    [Fact(DisplayName = "Two expiry runs at once expire each hold once")]
    public async Task Two_expiry_runs_expire_each_hold_once()
    {
        var accountId = await PlaceHoldAsync(100m);
        await PassExpiryAsync(accountId);
        await using var blocker = await Api.LockAccountAsync(accountId);

        var first = ExpireAsync(DateTimeOffset.UtcNow);
        var second = ExpireAsync(DateTimeOffset.UtcNow);
        await Api.WaitForBlockedAsync(2, first, second);
        await blocker.CommitAsync();

        (await Task.WhenAll(first, second)).Sum().Should().Be(1);
        await AssertConsistentAsync(accountId);
    }

    private async Task<Guid> PlaceHoldAsync(decimal amount)
    {
        var card = await Api.SeedCardAsync(100m);
        await Api.CallAsync<HoldService, AuthorizationHoldEntity>(x => x.AuthorizeAsync(card.AccountId, card.CardId, "VISA", "0100", Stan, Rrn, null,
            "MERCHANT01", "5411", "EC", null, amount, DateTimeOffset.UtcNow, CancellationToken.None));
        return card.AccountId;
    }

    private async Task<IssuerApi.OpenTransaction> CaptureInProgressAsync(Guid accountId, decimal amount)
    {
        var open = await Api.LockAccountAsync(accountId);
        var hold = await open.Db.AuthorizationHolds.SingleAsync(x => x.AccountId == accountId);
        hold.CapturedAmount = amount;
        hold.Status = HoldStatus.PartiallyCaptured;
        AddEntry(open.Db, accountId, LedgerEntryType.Clearing, amount);
        await open.Db.SaveChangesAsync();
        return open;
    }

    private static async Task ReleaseInProgressAsync(CardVaultDbContext db, Guid accountId)
    {
        var hold = await db.AuthorizationHolds.SingleAsync(x => x.AccountId == accountId);
        hold.Status = HoldStatus.Expired;
        AddEntry(db, accountId, LedgerEntryType.AuthorizationHold, -hold.Amount);
        await db.SaveChangesAsync();
    }

    private static void AddEntry(CardVaultDbContext db, Guid accountId, LedgerEntryType type, decimal amount) =>
        db.LedgerEntries.Add(new LedgerEntryEntity
        {
            Id = Guid.NewGuid(), AccountId = accountId, Type = type, Amount = amount, Description = "TEST", PostedOn = DateTimeOffset.UtcNow
        });
}
