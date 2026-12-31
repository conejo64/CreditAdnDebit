using IsoSwitch.Application.Config;
using IsoSwitch.Application.Features.Issuer;
using IsoSwitch.Infrastructure.Persistence;
using IsoSwitch.Infrastructure.Persistence.Transactions;
using IsoSwitch.Infrastructure.SwitchIso8583.Iso;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace IsoSwitch.Application.Features.Transactions.Commands.ReversalTransaction;

public class ReversalTransactionCommandHandler : IRequestHandler<ReversalTransactionCommand, ReversalTransactionResult>
{
    private readonly IsoSwitchDbContext _db;
    private readonly ConnectorRegistry _registry;
    private readonly IHsmService _hsmSvc;
    private readonly ISwitchEventPublisher _publisher;
    private readonly ILinkedReversalAudit _audit;
    private readonly IssuerTransactionService _issuer;

    public ReversalTransactionCommandHandler(
        IsoSwitchDbContext db,
        ConnectorRegistry registry,
        IHsmService hsmSvc,
        ISwitchEventPublisher publisher,
        ILinkedReversalAudit audit,
        IssuerTransactionService issuer)
    {
        _db = db;
        _registry = registry;
        _hsmSvc = hsmSvc;
        _publisher = publisher;
        _audit = audit;
        _issuer = issuer;
    }

    public async Task<ReversalTransactionResult> Handle(ReversalTransactionCommand request, CancellationToken ct)
    {
        if (request.IdempotencyKey == Guid.Empty)
            throw new ArgumentException("A reversal identity is required.", nameof(request));

        // 1. Find Original Transaction
        var tx = await _db.Transactions.FirstOrDefaultAsync(x => x.TraceId == request.OriginalTraceId, ct);
        
        if (tx is null)
        {
            throw new InvalidOperationException("Original transaction not found");
        }

        if (IssuerTransactionService.IsIssuer(tx.ConnectorId))
            return await _issuer.ReverseAsync(request, tx, ct);

        var traceId = tx.TraceId;
        var previous = await FindAttempt(traceId, request.IdempotencyKey, ct);
        if (previous != null)
            return Result(previous);

        if (tx.Status == "REVERSED")
            return new(traceId, tx.ResponseCode ?? "", tx.Status, tx.Decision ?? tx.Status);

        // Never take over a scheduled worker operation or redispatch pre-migration evidence.
        if (tx.InDoubt || tx.ReversalScheduledOn != null || tx.ReversalState == "REVERSAL_PENDING" ||
            await _db.IsoMessageLogs.AnyAsync(x => x.TraceId == traceId &&
                x.ReversalId == request.IdempotencyKey, ct))
            return Unconfirmed(traceId);

        // 2. Build ISO 0400 Message
        var iso = new IsoMessage
        {
            Mti = "0400"
        };
        iso.Set(11, tx.Stan);
        iso.Set(41, request.TerminalId ?? tx.TerminalId ?? "N/A");
        iso.Set(42, request.MerchantId ?? tx.MerchantId ?? "N/A");
        iso.Set(49, request.Currency ?? tx.Currency ?? "USD");
        
        var now = DateTimeOffset.UtcNow;
        iso.Set(7, now.ToString("MMddHHmmss"));
        iso.Set(12, now.ToString("HHmmss"));
        iso.Set(13, now.ToString("MMdd"));
        iso.Set(37, Guid.NewGuid().ToString("N")[..12].ToUpperInvariant());

        if (!string.IsNullOrWhiteSpace(request.PinBlock))
            iso.Set(52, request.PinBlock.Trim());
        if (!string.IsNullOrWhiteSpace(request.EmvTlv))
            iso.Set(55, request.EmvTlv.Trim().ToUpperInvariant());

        iso.Set(64, _hsmSvc.ComputeMacHex("DEMO"));
        iso.Set(128, _hsmSvc.ComputeMacHex("DEMO128"));

        var connector = _registry.Get(tx.ConnectorId);
        var attempt = new ReversalAttempt
        {
            TraceId = traceId, ReversalId = request.IdempotencyKey, Rrn = iso.Get(37)
        };
        _db.ReversalAttempts.Add(attempt);
        tx.ReversalAttemptedOn = now;
        tx.ReversalAttempts++;
        tx.ReversalState = "REVERSAL_PENDING";
        tx.ReversalStatus = "PENDING";
        tx.InDoubt = true;
        try
        {
            // Commit the claim and operator-visible pending state before network I/O.
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
               { SqlState: PostgresErrorCodes.UniqueViolation,
                 ConstraintName: "PK_ReversalAttempts" or "IX_ReversalAttempts_TraceId" })
        {
            _db.Entry(attempt).State = EntityState.Detached;
            await _db.Entry(tx).ReloadAsync(ct);
            var winner = await FindAttempt(traceId, request.IdempotencyKey, ct);
            return winner == null ? Unconfirmed(traceId) : Result(winner);
        }

        IsoMessage? response;
        try
        {
            ct.ThrowIfCancellationRequested();
            response = await connector.ReversalAsync(iso, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // The committed claim still prevents a blind retry.
        }
        catch (Exception)
        {
            response = null;
        }

        if (response != null)
            await _audit.LogReversalAsync(traceId, attempt.ReversalId, response, ct);

        var code = response?.Fields.GetValueOrDefault(39);
        attempt.ResponseCode = code is { Length: 2 } ? code : "";
        attempt.Outcome = (connector.ConnectorId, response?.Mti, code) switch
        {
            ("SIMULATOR", "0410", "00") => "REVERSED",
            ("SIMULATOR", "0410", "05") => TransactionStatuses.Declined,
            _ => TransactionStatuses.InDoubt
        };

        tx.UpdatedOn = DateTimeOffset.UtcNow;
        if (attempt.Outcome == "REVERSED")
        {
            tx.Status = tx.Decision = "REVERSED";
            tx.ResponseCode = attempt.ResponseCode;
            tx.ReversalStatus = "CONFIRMED";
            tx.ReversalState = "REVERSAL_CONFIRMED";
            tx.ReversalConfirmedOn = tx.CompletedOn = tx.UpdatedOn;
            tx.InDoubt = false;
        }
        else if (attempt.Outcome == TransactionStatuses.Declined)
        {
            tx.ReversalStatus = "FAILED";
            tx.ReversalState = "REVERSAL_FAILED";
            tx.InDoubt = false;
        }

        await _db.SaveChangesAsync(ct);

        if (response != null)
            await _publisher.PublishIsoAsync(traceId, new
            {
                type = "sw.iso.received", traceId, mti = response.Mti,
                connectorId = tx.ConnectorId, at = DateTimeOffset.UtcNow
            }, ct);

        if (attempt.Outcome == "REVERSED")
            await _publisher.PublishTxAsync(traceId, new
            {
                type = "sw.tx.updated", traceId, status = tx.Status, decision = tx.Decision,
                responseCode = tx.ResponseCode, connectorId = tx.ConnectorId, updatedOn = tx.UpdatedOn
            }, ct);

        return Result(attempt);
    }

    private Task<ReversalAttempt?> FindAttempt(string traceId, Guid key, CancellationToken ct) =>
        _db.ReversalAttempts.AsNoTracking().SingleOrDefaultAsync(
            x => x.TraceId == traceId && x.ReversalId == key, ct);

    private static ReversalTransactionResult Unconfirmed(string traceId) =>
        new(traceId, "", TransactionStatuses.InDoubt, TransactionStatuses.InDoubt);

    private static ReversalTransactionResult Result(ReversalAttempt attempt) =>
        attempt.Outcome == "PENDING" ? Unconfirmed(attempt.TraceId) :
            new(attempt.TraceId, attempt.ResponseCode, attempt.Outcome, attempt.Outcome);
}
