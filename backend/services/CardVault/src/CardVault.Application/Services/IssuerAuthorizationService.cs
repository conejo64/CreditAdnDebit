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
using Microsoft.Extensions.Logging;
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
    private const string CaptureMti = "0200";
    private const string ReversalMti = "0400";

    private const string ApprovedCode = "00";
    private const string NothingToReverseCode = "12";
    private const string AboveAuthorizedCode = "13";
    private const string UnknownCardCode = "14";
    private const string NotUsableCode = "25";

    private static readonly TimeSpan FollowUpLimit = TimeSpan.FromSeconds(1);

    private readonly CardVaultDbContext _db;
    private readonly HoldService _holds;
    private readonly LedgerService _ledger;
    private readonly BillingService _billing;
    private readonly NotificationService _notifications;
    private readonly AuditService _audit;
    private readonly ILogger<IssuerAuthorizationService> _logger;

    public IssuerAuthorizationService(CardVaultDbContext db, HoldService holds, LedgerService ledger, BillingService billing,
        NotificationService notifications, AuditService audit, ILogger<IssuerAuthorizationService> logger)
    {
        _db = db;
        _holds = holds;
        _ledger = ledger;
        _billing = billing;
        _notifications = notifications;
        _audit = audit;
        _logger = logger;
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
            if (await _db.IssuerAuthorizationOperations.AnyAsync(x => x.OperationId == id, ct)) throw new IssuerOperationConflictException();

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

        var captured = await _db.WithAccountLockAsync(accountId.Value, () => ReleaseVoidedAsync(id, ct), ct);
        if (captured > 0m)
            _logger.LogError("Authorization {AuthorizationId} was voided with {CapturedAmount} already captured, which stays posted.", id, captured);
        return voided;
    }

    /// <summary>Returns the captured amount, which a void does not give back: it should be zero.</summary>
    private async Task<decimal> ReleaseVoidedAsync(Guid id, CancellationToken ct)
    {
        var authorization = await _db.IssuerAuthorizations.SingleAsync(x => x.Id == id, ct);
        if (authorization.Status != IssuerAuthorizationStatus.Approved) return 0m;

        var now = DateTimeOffset.UtcNow;
        var hold = await _db.AuthorizationHolds.SingleAsync(x => x.Id == authorization.HoldId, ct);
        await ReleaseAsync(hold, now, ct);

        authorization.Status = IssuerAuthorizationStatus.Voided;
        authorization.ResponseCode = NotUsableCode;
        authorization.VoidedOn = now;
        await _db.SaveChangesAsync(ct);
        return hold.CapturedAmount;
    }

    /// <summary>Releases what is pending, if anything, and journals it. Returns the released amount.</summary>
    private async Task<decimal> ReleaseAsync(AuthorizationHoldEntity hold, DateTimeOffset now, CancellationToken ct)
    {
        if (!HoldService.IsPending(hold)) return 0m;

        var rrn = NewRrn();
        var released = HoldService.ReleasePending(_db, hold, HoldStatus.Released, $"AUTH RELEASE {Network} MTI:{ReversalMti} STAN:{hold.Stan} RRN:{rrn}", now);
        AddJournal(hold.AccountId, SwitchTxnType.Reversal, ReversalMti, hold.Stan, rrn, released, "posted", now);
        await _audit.WriteAsync("holds.auth.released",
            new { accountId = hold.AccountId, holdId = hold.Id, network = Network, mti = ReversalMti, stan = hold.Stan, rrn, amount = released },
            null, TraceId, ct);
        return released;
    }

    /// <summary>
    /// Posts part or all of an authorized purchase. The statement and the notification follow the commit
    /// and cannot undo it.
    /// </summary>
    public async Task<IssuerDecision> CaptureAsync(Guid id, Guid operationId, IssuerCaptureRequest request, CancellationToken ct)
    {
        PostedCapture? posted = null;
        var operation = new IssuerAuthorizationOperationEntity
        {
            OperationId = operationId,
            AuthorizationId = id,
            Type = IssuerOperationType.Capture,
            Fingerprint = Fingerprint("capture", id.ToString(), Money(request.Amount), request.Stan),
            Amount = request.Amount
        };

        var stored = await RunOnceAsync(operation, async (hold, cardId, now) =>
        {
            var refusal = RefusalOf(hold, request.Amount, now);
            if (refusal is not null)
            {
                operation.ResponseCode = refusal;
                return;
            }

            posted = await PostCaptureAsync(hold, cardId, request, now, ct);
            operation.ResponseCode = ApprovedCode;
        }, ct);

        if (posted is not null) await FollowCaptureAsync(posted, operationId);
        return ToDecision(stored.ResponseCode);
    }

    private static string? RefusalOf(AuthorizationHoldEntity hold, decimal amount, DateTimeOffset now)
    {
        if (hold.Status == HoldStatus.Captured) return AboveAuthorizedCode;
        // The expiry runs periodically: a hold past its date is expired even if it was not swept yet.
        if (!HoldService.IsPending(hold) || hold.ExpiresOn <= now) return NotUsableCode;
        return amount > hold.Amount - hold.CapturedAmount ? AboveAuthorizedCode : null;
    }

    private async Task<PostedCapture> PostCaptureAsync(AuthorizationHoldEntity hold, Guid? cardId, IssuerCaptureRequest request, DateTimeOffset now, CancellationToken ct)
    {
        var rrn = NewRrn();
        var entry = await _ledger.AddEntryAsync(hold.AccountId, LedgerEntryType.Clearing, request.Amount,
            $"CLEARING {Network} MTI:{CaptureMti} STAN:{request.Stan} RRN:{rrn}", now, ct);
        HoldService.MarkCaptured(hold, request.Amount, entry.Id, now);
        AddJournal(hold.AccountId, SwitchTxnType.Clearing, CaptureMti, request.Stan, rrn, request.Amount, "posted", now, entry.Id);

        await _audit.WriteAsync("holds.clearing.captured",
            new { accountId = hold.AccountId, holdId = hold.Id, network = Network, mti = CaptureMti, stan = request.Stan, rrn, merchantId = hold.MerchantId, mcc = hold.MerchantCategory, amount = request.Amount },
            null, TraceId, ct);
        return new(hold.AccountId, cardId, request.Amount, hold.MerchantId ?? Network, now);
    }

    /// <summary>
    /// The money is already posted: the caller may be gone, so its cancellation is ignored, and each step
    /// has its own short limit so that the answer does not wait for a slow dependency.
    /// </summary>
    private async Task FollowCaptureAsync(PostedCapture capture, Guid operationId)
    {
        await TryAsync("Open statement recalculation", operationId, ct =>
            _billing.RecalculateOpenStatementAsync(capture.AccountId, capture.PostedOn, ct));
        await TryAsync("Customer notification", operationId, ct =>
            _notifications.CreateTransactionNotificationAsync(capture.AccountId, capture.CardId, capture.Amount, "USD",
                capture.Merchant, "issuer.capture.posted", $"issuer-{operationId:N}", ct));
    }

    private async Task TryAsync(string step, Guid operationId, Func<CancellationToken, Task> action)
    {
        _db.ChangeTracker.Clear();
        using var limit = new CancellationTokenSource(FollowUpLimit);
        try
        {
            await action(limit.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Step} failed after capture {OperationId} (non-fatal).", step, operationId);
        }
    }

    /// <summary>Releases what was not captured.</summary>
    public async Task<IssuerReversalDecision> ReverseAsync(Guid id, Guid operationId, CancellationToken ct)
    {
        var operation = new IssuerAuthorizationOperationEntity
        {
            OperationId = operationId,
            AuthorizationId = id,
            Type = IssuerOperationType.Reversal,
            Fingerprint = Fingerprint("reversal", id.ToString())
        };

        var stored = await RunOnceAsync(operation, async (hold, cardId, now) =>
        {
            if (hold.Status == HoldStatus.Captured)
            {
                operation.ResponseCode = NothingToReverseCode;
                return;
            }

            operation.Amount = await ReleaseAsync(hold, now, ct);
            operation.ResponseCode = ApprovedCode;
        }, ct);

        return new(ToDecision(stored.ResponseCode).Decision, stored.ResponseCode, stored.Amount);
    }

    /// <summary>
    /// Stores the operation and runs <paramref name="apply"/> on the hold of its authorization in one
    /// transaction. Without an approved authorization the operation is stored as declined. A repeated
    /// operation returns what the first one stored.
    /// </summary>
    private async Task<IssuerAuthorizationOperationEntity> RunOnceAsync(IssuerAuthorizationOperationEntity operation, Func<AuthorizationHoldEntity, Guid?, DateTimeOffset, Task> apply, CancellationToken ct)
    {
        operation.ResponseCode = NotUsableCode;
        operation.CreatedOn = DateTimeOffset.UtcNow;
        // Read once: an authorization that appears later was not locked, so it counts as unknown.
        var accountId = await AccountOfAsync(operation.AuthorizationId, ct);

        try
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            if (accountId is not null) await _db.LockAccountAsync(accountId.Value, ct);
            if (await _db.IssuerAuthorizations.AnyAsync(x => x.Id == operation.OperationId, ct)) throw new IssuerOperationConflictException();

            _db.IssuerAuthorizationOperations.Add(operation);
            await _db.SaveChangesAsync(ct);

            if (accountId is not null)
            {
                var authorization = await _db.IssuerAuthorizations.AsNoTracking().SingleAsync(x => x.Id == operation.AuthorizationId, ct);
                if (authorization.Status == IssuerAuthorizationStatus.Approved)
                {
                    var hold = await _db.AuthorizationHolds.SingleAsync(x => x.Id == authorization.HoldId, ct);
                    await apply(hold, authorization.CardId, DateTimeOffset.UtcNow);
                    await _db.SaveChangesAsync(ct);
                }
            }

            await tx.CommitAsync(ct);
            return operation;
        }
        catch (DbUpdateException ex) when (IsRepeated(ex, CardVaultDbContext.IssuerAuthorizationOperationsKey))
        {
            _db.ChangeTracker.Clear();
        }

        var stored = await _db.IssuerAuthorizationOperations.AsNoTracking().SingleAsync(x => x.OperationId == operation.OperationId, ct);
        return stored.Fingerprint == operation.Fingerprint ? stored : throw new IssuerOperationConflictException();
    }

    private sealed record PostedCapture(Guid AccountId, Guid? CardId, decimal Amount, string Merchant, DateTimeOffset PostedOn);

    private Task<Guid?> AccountOfAsync(Guid id, CancellationToken ct)
        => _db.IssuerAuthorizations.AsNoTracking().Where(x => x.Id == id).Select(x => x.AccountId).FirstOrDefaultAsync(ct);

    private void AddJournal(Guid accountId, SwitchTxnType type, string mti, string stan, string rrn, decimal amount, string status, DateTimeOffset now, Guid? ledgerEntryId = null)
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
            LedgerEntryId = ledgerEntryId,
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
