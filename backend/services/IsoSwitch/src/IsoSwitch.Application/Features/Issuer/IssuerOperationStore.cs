using System.Text.Json;
using IsoSwitch.Infrastructure.Persistence;
using IsoSwitch.Infrastructure.Persistence.Transactions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace IsoSwitch.Application.Features.Issuer;

/// <summary>
/// Issuer operations in PostgreSQL. Every state change is conditional and commits together with the
/// transaction it decides, so of a request handler and any number of workers only one wins.
/// </summary>
public sealed class IssuerOperationStore(IsoSwitchDbContext db)
{
    public Task<IssuerOperation?> FindAsync(Guid id, CancellationToken ct) =>
        db.IssuerOperations.AsNoTracking().SingleOrDefaultAsync(o => o.OperationId == id, ct);

    public Task<TransactionEntity?> FindTransactionAsync(string traceId, CancellationToken ct) =>
        db.Transactions.AsNoTracking().SingleOrDefaultAsync(t => t.TraceId == traceId, ct);

    /// <summary>Whether another route already used this key.</summary>
    public async Task<bool> IsKeyUsedAsync(Guid id, CancellationToken ct)
    {
        var key = id.ToString();
        return await db.Transactions.AnyAsync(t => t.IdempotencyKey != null && t.IdempotencyKey.ToLower() == key, ct) ||
               await db.ReversalAttempts.AnyAsync(a => a.ReversalId == id, ct);
    }

    public Task<ReversalAttempt?> FindReversalAsync(IssuerOperation operation, CancellationToken ct) =>
        db.ReversalAttempts.AsNoTracking().SingleOrDefaultAsync(
            a => a.TraceId == operation.TraceId && a.ReversalId == operation.OperationId, ct);

    /// <summary>Stores the operation with its transaction. False when the key or the trace is already taken.</summary>
    public Task<bool> TryCreateAsync(IssuerOperation operation, TransactionEntity transaction) =>
        TryCreateAsync(operation, transaction, () => Task.CompletedTask);

    /// <summary>
    /// Stores a reversal and marks its original. False when the key is taken or the original has another
    /// reversal that was not declined.
    /// </summary>
    public Task<bool> TryCreateReversalAsync(IssuerOperation operation)
    {
        // CardVault generates the RRN of issuer operations.
        var attempt = new ReversalAttempt { TraceId = operation.TraceId, ReversalId = operation.OperationId, Rrn = "" };
        return TryCreateAsync(operation, attempt, () => TransactionOf(operation).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.ReversalState, "REVERSAL_PENDING")
            .SetProperty(t => t.ReversalStatus, "PENDING")
            .SetProperty(t => t.ReversalAttemptedOn, DateTimeOffset.UtcNow)
            .SetProperty(t => t.ReversalAttempts, t => t.ReversalAttempts + 1), CancellationToken.None));
    }

    private async Task<bool> TryCreateAsync(IssuerOperation operation, object row, Func<Task> alsoSave)
    {
        db.IssuerOperations.Add(operation);
        db.Add(row);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
            await db.SaveChangesAsync(CancellationToken.None);
            await alsoSave();
            await transaction.CommitAsync(CancellationToken.None);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public Task<bool> SettleAuthorizationAsync(IssuerOperation operation, bool approved, string responseCode) =>
        MoveAsync(operation, IssuerOperationStates.Armed, IssuerOperationStates.Settled, null, null, () => SetOutcomeAsync(
            operation.TraceId, "0110", approved ? TransactionStatuses.Confirmed : TransactionStatuses.Declined, approved, responseCode));

    public Task<bool> BeginVoidAsync(IssuerOperation operation, string responseCode, string? error) =>
        MoveAsync(operation, IssuerOperationStates.Armed, IssuerOperationStates.Voiding, DateTimeOffset.UtcNow, error, () =>
            SetOutcomeAsync(operation.TraceId, "0110", TransactionStatuses.Declined, false, responseCode));

    public Task<bool> CompleteVoidAsync(IssuerOperation operation) =>
        MoveAsync(operation, IssuerOperationStates.Voiding, IssuerOperationStates.Voided, null, null, () => Task.CompletedTask);

    public Task<bool> SettleCaptureAsync(IssuerOperation operation, bool approved, string responseCode) =>
        MoveAsync(operation, IssuerOperationStates.Sending, IssuerOperationStates.Settled, null, null, () => SetOutcomeAsync(
            operation.TraceId, "0210", approved ? TransactionStatuses.Captured : TransactionStatuses.Declined, approved, responseCode));

    public Task<bool> SettleReversalAsync(IssuerOperation operation, bool approved, string responseCode) =>
        MoveAsync(operation, IssuerOperationStates.Sending, IssuerOperationStates.Settled, null, null, async () =>
        {
            var now = DateTimeOffset.UtcNow;
            await SetReversalAsync(operation, approved ? "REVERSED" : TransactionStatuses.Declined, responseCode);
            if (approved)
                await TransactionOf(operation).ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Status, "REVERSED")
                    .SetProperty(t => t.Decision, "REVERSED")
                    .SetProperty(t => t.ResponseCode, responseCode)
                    .SetProperty(t => t.ReversalState, "REVERSAL_CONFIRMED")
                    .SetProperty(t => t.ReversalStatus, "CONFIRMED")
                    .SetProperty(t => t.ReversalConfirmedOn, now)
                    .SetProperty(t => t.CompletedOn, now)
                    .SetProperty(t => t.UpdatedOn, now), CancellationToken.None);
            else
                await TransactionOf(operation).ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.ReversalState, "REVERSAL_FAILED")
                    .SetProperty(t => t.ReversalStatus, "FAILED")
                    .SetProperty(t => t.UpdatedOn, now), CancellationToken.None);
        });

    /// <summary>CardVault refused the operation itself: an operator must resolve it.</summary>
    public Task<bool> FailAsync(IssuerOperation operation, string? error) =>
        MoveAsync(operation, IssuerOperationStates.Sending, IssuerOperationStates.Failed, null, error, async () =>
        {
            // A capture is in doubt itself; a reversal leaves the original's status and marks it.
            var isCapture = operation.Type == IssuerOperationTypes.Capture;
            if (!isCapture) await SetReversalAsync(operation, TransactionStatuses.InDoubt, "");
            await TransactionOf(operation).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, t => isCapture ? TransactionStatuses.InDoubt : t.Status)
                .SetProperty(t => t.InDoubt, true)
                .SetProperty(t => t.UpdatedOn, DateTimeOffset.UtcNow), CancellationToken.None);
        });

    public Task RetryAsync(IssuerOperation operation, string state, DateTimeOffset nextAttemptOn, string? error) =>
        db.IssuerOperations.Where(o => o.OperationId == operation.OperationId && o.State == state)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Attempts, o => o.Attempts + 1)
                .SetProperty(o => o.NextAttemptOn, nextAttemptOn)
                .SetProperty(o => o.LastErrorCode, error), CancellationToken.None);

    /// <summary>
    /// Takes due operations until <paramref name="leaseUntil"/>. Another instance skips them, and
    /// takes them over after that moment if this one dies.
    /// </summary>
    public Task<List<IssuerOperation>> ClaimDueAsync(int count, DateTimeOffset leaseUntil, CancellationToken ct) =>
        db.IssuerOperations.FromSqlInterpolated($"""
            WITH due AS MATERIALIZED (
                SELECT "OperationId" FROM "IssuerOperations"
                WHERE "NextAttemptOn" <= {DateTimeOffset.UtcNow}
                ORDER BY "NextAttemptOn" LIMIT {count}
                FOR UPDATE SKIP LOCKED)
            UPDATE "IssuerOperations" o SET "NextAttemptOn" = {leaseUntil}
            FROM due WHERE o."OperationId" = due."OperationId"
            RETURNING o.*
            """).AsNoTracking().ToListAsync(ct);

    private async Task<bool> MoveAsync(
        IssuerOperation operation, string from, string to, DateTimeOffset? nextAttemptOn, string? error, Func<Task> saveOutcome)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var moved = await db.IssuerOperations.Where(o => o.OperationId == operation.OperationId && o.State == from)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.State, to)
                .SetProperty(o => o.NextAttemptOn, nextAttemptOn)
                .SetProperty(o => o.LastErrorCode, error), CancellationToken.None);
        if (moved == 0) return false;

        await saveOutcome();
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    private Task SetReversalAsync(IssuerOperation operation, string outcome, string responseCode) =>
        db.ReversalAttempts.Where(a => a.TraceId == operation.TraceId && a.ReversalId == operation.OperationId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.Outcome, outcome)
                .SetProperty(a => a.ResponseCode, responseCode), CancellationToken.None);

    private IQueryable<TransactionEntity> TransactionOf(IssuerOperation operation) =>
        db.Transactions.Where(t => t.TraceId == operation.TraceId);

    private Task SetOutcomeAsync(string traceId, string mti, string status, bool approved, string responseCode)
    {
        var response = JsonSerializer.Serialize(new { mti, fields = new Dictionary<int, string> { [39] = responseCode } });
        return db.Transactions.Where(t => t.TraceId == traceId).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.Status, status)
            .SetProperty(t => t.Decision, approved ? "APPROVED" : "DECLINED")
            .SetProperty(t => t.ResponseCode, responseCode)
            .SetProperty(t => t.ResponseJson, response)
            .SetProperty(t => t.UpdatedOn, DateTimeOffset.UtcNow), CancellationToken.None);
    }
}
