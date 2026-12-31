using CardVault.Application.Contracts;
using CardVault.Application.Services;
using CardVault.Domain;
using CardVault.Infrastructure.Persistence.Billing;
using CardVault.Infrastructure.Persistence.Issuer;
using CardVault.IntegrationTests.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CardVault.IntegrationTests.IssuerAuthorizations;

[Collection(IntegrationTestCollection.Name)]
[Trait(Category.TraitName, Category.Integration)]
public abstract class IssuerTestBase(IssuerApi api) : IClassFixture<IssuerApi>
{
    protected static readonly IssuerDecision Approved = new("APPROVED", "00");

    protected IssuerApi Api { get; } = api;

    protected static IssuerDecision Declined(string code) => new("DECLINED", code);

    protected static IssuerAuthorizationRequest Purchase(string token, decimal amount, string stan = "000123",
        string bin = IssuerApi.Bin, string mcc = "5411", string country = "EC") => new()
        {
            CardToken = token, Bin = bin, Amount = amount, Mcc = mcc, CountryCode = country,
            MerchantId = "MERCHANT01", TerminalId = "TERM0001", Stan = stan
        };

    protected Task<IssuerDecision> AuthorizeAsync(Guid id, IssuerAuthorizationRequest request) =>
        Api.CallAsync<IssuerAuthorizationService, IssuerDecision>(x => x.AuthorizeAsync(id, request, CancellationToken.None));

    protected Task<IssuerVoidResult> VoidAsync(Guid id) =>
        Api.CallAsync<IssuerAuthorizationService, IssuerVoidResult>(x => x.VoidAsync(id, CancellationToken.None));

    protected Task<AvailableCreditService.AvailableCreditResult> CreditAsync(Guid accountId) =>
        Api.CallAsync<AvailableCreditService, AvailableCreditService.AvailableCreditResult>(x => x.GetAsync(accountId, CancellationToken.None));

    protected async Task<List<AuthorizationHoldEntity>> HoldsAsync(Guid accountId)
    {
        await using var db = Api.OpenDb();
        return await db.AuthorizationHolds.AsNoTracking().Where(x => x.AccountId == accountId).ToListAsync();
    }

    protected async Task<IssuerAuthorizationEntity?> StoredAsync(Guid id)
    {
        await using var db = Api.OpenDb();
        return await db.IssuerAuthorizations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id);
    }

    /// <summary>Holds, ledger and credit tell the same story: what is not pending was captured or given back.</summary>
    protected async Task AssertConsistentAsync(Guid accountId)
    {
        await using var db = Api.OpenDb();
        var holds = await db.AuthorizationHolds.AsNoTracking().Where(x => x.AccountId == accountId).ToListAsync();
        var entries = await db.LedgerEntries.AsNoTracking().Where(x => x.AccountId == accountId).ToListAsync();

        entries.Where(x => x.Type == LedgerEntryType.Clearing).Sum(x => x.Amount)
            .Should().Be(holds.Sum(x => x.CapturedAmount), "every captured amount was posted once");

        var released = holds.Where(x => x.Status is HoldStatus.Released or HoldStatus.Expired).Sum(x => x.Amount - x.CapturedAmount);
        entries.Where(x => x.Type == LedgerEntryType.AuthorizationHold && x.Amount < 0).Sum(x => x.Amount)
            .Should().Be(-released, "only the pending amount was given back");
    }
}
