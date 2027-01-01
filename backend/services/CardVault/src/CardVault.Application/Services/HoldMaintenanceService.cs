using CardVault.Domain;
using CardVault.Infrastructure.Persistence;
using CardVault.Infrastructure.Persistence.Billing;
using Microsoft.EntityFrameworkCore;

namespace CardVault.Application.Services;

public sealed class HoldMaintenanceService
{
    private readonly CardVaultDbContext _db;
    private readonly AuditService _audit;

    public HoldMaintenanceService(CardVaultDbContext db, AuditService audit)
    {
        _db = db;
        _audit = audit;
    }

    /// <summary>
    /// Expires Active and PartiallyCaptured holds whose ExpiresOn is at or before <paramref name="now"/>.
    /// The pending amount is released through the hold status; the ledger only receives a shadow
    /// <see cref="LedgerEntryType.AuthorizationHold"/> entry that nets the original hold entry to zero,
    /// so the posted balance is never affected. Each account is expired in its own transaction, under the
    /// account lock, so a capture in progress is never overwritten. Returns the number of holds expired.
    /// </summary>
    public async Task<int> ExpireDueHoldsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var due = await _db.AuthorizationHolds.AsNoTracking()
            .Where(x => (x.Status == HoldStatus.Active || x.Status == HoldStatus.PartiallyCaptured)
                        && x.ExpiresOn <= now)
            .Select(x => new { x.Id, x.AccountId })
            .Take(500)
            .ToListAsync(ct);

        var expired = 0;
        foreach (var account in due.GroupBy(x => x.AccountId, x => x.Id))
            expired += await _db.WithAccountLockAsync(account.Key, () => ExpireAsync(account.ToList(), now, ct), ct);

        if (expired == 0) return 0;

        await _audit.WriteAsync("holds.expired",
            new { count = expired },
            correlationId: null,
            traceId: System.Diagnostics.Activity.Current?.TraceId.ToString(),
            ct: ct);

        return expired;
    }

    private async Task<int> ExpireAsync(List<Guid> ids, DateTimeOffset now, CancellationToken ct)
    {
        // Read again under the lock: another operation may have closed the hold meanwhile.
        var holds = await _db.AuthorizationHolds
            .Where(x => ids.Contains(x.Id) && (x.Status == HoldStatus.Active || x.Status == HoldStatus.PartiallyCaptured))
            .ToListAsync(ct);

        foreach (var h in holds)
            HoldService.ReleasePending(_db, h, HoldStatus.Expired, $"HOLD EXPIRED {h.Network} STAN:{h.Stan} RRN:{h.Rrn}", now);

        await _db.SaveChangesAsync(ct);
        return holds.Count;
    }
}
