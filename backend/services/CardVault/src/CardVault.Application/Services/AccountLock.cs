using CardVault.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CardVault.Application.Services;

/// <summary>
/// Serializes per account every operation that changes a hold: the row lock on the account blocks
/// until any other transaction that holds it commits or rolls back.
/// </summary>
internal static class AccountLock
{
    public static Task LockAccountAsync(this CardVaultDbContext db, Guid accountId, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"SELECT 1 FROM \"Accounts\" WHERE \"Id\" = {accountId} FOR UPDATE", ct);

    /// <summary>
    /// Runs <paramref name="action"/> in one transaction that first locks the account. The InMemory
    /// provider of the unit tests has neither transactions nor raw SQL, so it runs unlocked there.
    /// </summary>
    public static async Task<T> WithAccountLockAsync<T>(this CardVaultDbContext db, Guid accountId, Func<Task<T>> action, CancellationToken ct)
    {
        if (!db.Database.IsRelational()) return await action();

        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await db.LockAccountAsync(accountId, ct);
        var result = await action();
        if (tx is not null) await tx.CommitAsync(ct);
        return result;
    }
}
