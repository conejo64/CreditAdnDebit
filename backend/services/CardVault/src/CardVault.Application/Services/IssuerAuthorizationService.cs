using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CardVault.Application.Contracts;
using CardVault.Domain;
using CardVault.Infrastructure.Persistence;
using CardVault.Infrastructure.Persistence.Billing;
using CardVault.Infrastructure.Persistence.Issuer;
using CardVault.Infrastructure.Persistence.Switch;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CardVault.Application.Services;

/// <summary>
/// Decides the operations that the switch asks for cards issued here. The id sent by the switch is the
/// primary key of the stored result, so each operation has one effect: whoever inserts it second fails,
/// rolls back and reads the first result. PostgreSQL only.
/// <para>
/// Order inside every transaction: lock the account, insert the id, decide, save. Inserting before
/// locking could deadlock, because the foreign key also locks the account row.
/// </para>
/// </summary>
public sealed class IssuerAuthorizationService
{
    private const string Network = "CARDVAULT";
    private const string AuthorizationMti = "0100";
    private const string ReversalMti = "0400";

    private const string ApprovedCode = "00";
    private const string UnknownCardCode = "14";
    private const string NotUsableCode = "25";

    private readonly CardVaultDbContext _db;
    private readonly HoldService _holds;
    private readonly AuditService _audit;

    public IssuerAuthorizationService(CardVaultDbContext db, HoldService holds, AuditService audit)
    {
        _db = db;
        _holds = holds;
        _audit = audit;
    }

    public async Task<IssuerDecision> AuthorizeAsync(Guid id, IssuerAuthorizationRequest request, CancellationToken ct)
    {
        // Country rules compare the exact text, and a rule that does not match is skipped, not failed.
        var country = request.CountryCode.ToUpperInvariant();
        var fingerprint = Fingerprint(request.CardToken, request.Bin, Money(request.Amount), request.Mcc, country, request.MerchantId, request.TerminalId, request.Stan);

        var card = await _db.Cards.AsNoTracking()
            .Where(x => x.PanToken == request.CardToken && x.Bin == request.Bin)
            .Select(x => new { x.Id, x.AccountId })
            .FirstOrDefaultAsync(ct);

        try
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            if (card is not null) await _db.LockAccountAsync(card.AccountId, ct);

            var authorization = new IssuerAuthorizationEntity
            {
                Id = id,
                Fingerprint = fingerprint,
                AccountId = card?.AccountId,
                CardId = card?.Id,
                Amount = request.Amount,
                Status = IssuerAuthorizationStatus.Declined,
                ResponseCode = UnknownCardCode,
                CreatedOn = DateTimeOffset.UtcNow
            };
            _db.IssuerAuthorizations.Add(authorization);
            await _db.SaveChangesAsync(ct);

            if (card is not null) await DecideAsync(authorization, card.AccountId, card.Id, request, country, ct);

            await tx.CommitAsync(ct);
            return ToDecision(authorization);
        }
        catch (DbUpdateException ex) when (IsRepeated(ex, CardVaultDbContext.IssuerAuthorizationsKey))
        {
            _db.ChangeTracker.Clear();
        }

        var stored = await _db.IssuerAuthorizations.AsNoTracking().SingleAsync(x => x.Id == id, ct);
        // A void that arrived first knows nothing about the content.
        if (stored.Fingerprint is not null && stored.Fingerprint != fingerprint) throw new IssuerOperationConflictException();
        return ToDecision(stored);
    }

    private async Task DecideAsync(IssuerAuthorizationEntity authorization, Guid accountId, Guid cardId, IssuerAuthorizationRequest request, string country, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var rrn = NewRrn();
        var outcome = await _holds.DecideAndPlaceHoldAsync(accountId, cardId, Network, AuthorizationMti, request.Stan, rrn, null,
            request.MerchantId, request.Mcc, country, null, request.Amount, now, ct);

        if (outcome.Decision.Approved)
        {
            authorization.Status = IssuerAuthorizationStatus.Approved;
            authorization.ResponseCode = ApprovedCode;
            authorization.HoldId = outcome.Hold!.Id;
            await _holds.RecordApprovalAsync(outcome, AuthorizationMti, request.Amount, ct);
        }
        else
        {
            var reason = outcome.Decision.Reason;
            authorization.ResponseCode = HoldResponseCodeCalculator.MapResponseCode(reason);
            await _audit.WriteAsync("risk.auth.declined",
                new { accountId, network = Network, mti = AuthorizationMti, stan = request.Stan, rrn, merchantId = request.MerchantId, mcc = request.Mcc, amount = request.Amount, reason },
                null, TraceId, ct);
        }

        // After the decision, so that this attempt counts for the next ones and not for itself.
        AddJournal(accountId, SwitchTxnType.Authorization, AuthorizationMti, request.Stan, rrn, request.Amount,
            outcome.Decision.Approved ? "posted" : "declined", now);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Leaves the authorization without a pending hold, whether it was approved or has not arrived yet.
    /// </summary>
    public async Task<IssuerVoidResult> VoidAsync(Guid id, CancellationToken ct)
    {
        var voided = new IssuerVoidResult("VOIDED");
        var now = DateTimeOffset.UtcNow;
        try
        {
            _db.IssuerAuthorizations.Add(new IssuerAuthorizationEntity
            {
                Id = id,
                Status = IssuerAuthorizationStatus.Voided,
                ResponseCode = NotUsableCode,
                CreatedOn = now,
                VoidedOn = now
            });
            await _db.SaveChangesAsync(ct);
            return voided;
        }
        catch (DbUpdateException ex) when (IsRepeated(ex, CardVaultDbContext.IssuerAuthorizationsKey))
        {
            _db.ChangeTracker.Clear();
        }

        var accountId = await AccountOfAsync(id, ct);
        if (accountId is null) return voided;

        await _db.WithAccountLockAsync(accountId.Value, () => ReleaseVoidedAsync(id, ct), ct);
        return voided;
    }

    private async Task<bool> ReleaseVoidedAsync(Guid id, CancellationToken ct)
    {
        var authorization = await _db.IssuerAuthorizations.SingleAsync(x => x.Id == id, ct);
        if (authorization.Status != IssuerAuthorizationStatus.Approved) return false;

        var now = DateTimeOffset.UtcNow;
        var hold = await _db.AuthorizationHolds.SingleAsync(x => x.Id == authorization.HoldId, ct);
        await ReleaseAsync(hold, now, ct);

        authorization.Status = IssuerAuthorizationStatus.Voided;
        authorization.ResponseCode = NotUsableCode;
        authorization.VoidedOn = now;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Releases what is pending, if anything, and journals it. Returns the released amount.</summary>
    private async Task<decimal> ReleaseAsync(AuthorizationHoldEntity hold, DateTimeOffset now, CancellationToken ct)
    {
        var rrn = NewRrn();
        var released = hold.Status is HoldStatus.Active or HoldStatus.PartiallyCaptured
            ? HoldService.ReleasePending(_db, hold, HoldStatus.Released, $"AUTH RELEASE {Network} MTI:{ReversalMti} STAN:{hold.Stan} RRN:{rrn}", now)
            : 0m;

        AddJournal(hold.AccountId, SwitchTxnType.Reversal, ReversalMti, hold.Stan, rrn, released, "posted", now);
        await _audit.WriteAsync("holds.auth.released",
            new { accountId = hold.AccountId, holdId = hold.Id, network = Network, mti = ReversalMti, stan = hold.Stan, rrn, amount = released },
            null, TraceId, ct);
        return released;
    }

    private Task<Guid?> AccountOfAsync(Guid id, CancellationToken ct)
        => _db.IssuerAuthorizations.AsNoTracking().Where(x => x.Id == id).Select(x => x.AccountId).FirstOrDefaultAsync(ct);

    private void AddJournal(Guid accountId, SwitchTxnType type, string mti, string stan, string rrn, decimal amount, string status, DateTimeOffset now)
        => _db.TxnJournal.Add(new TxnJournalEntity
        {
            Id = Guid.NewGuid(),
            Network = Network,
            Mti = mti,
            Stan = stan,
            Rrn = rrn,
            TxnType = type,
            AccountId = accountId,
            Amount = amount,
            Status = status,
            PostedOn = now,
            CreatedOn = now
        });

    private static IssuerDecision ToDecision(IssuerAuthorizationEntity authorization)
        => ToDecision(authorization.ResponseCode);

    private static IssuerDecision ToDecision(string responseCode)
        => new(responseCode == ApprovedCode ? IssuerDecision.Approved : IssuerDecision.Declined, responseCode);

    /// <summary>Any other constraint error is a failure, not a repeated operation.</summary>
    private static bool IsRepeated(DbUpdateException ex, string key)
        => ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } error && error.ConstraintName == key;

    private static string Fingerprint(params string?[] content)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(content))).ToLowerInvariant();

    private static string Money(decimal amount) => amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    private static string NewRrn() => RandomNumberGenerator.GetString("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ", 12);

    private static string? TraceId => Activity.Current?.TraceId.ToString();
}
