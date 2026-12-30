using System.Linq.Expressions;
using CardVault.Infrastructure.Identity.Auth;
using Microsoft.EntityFrameworkCore;

namespace CardVault.Application.Services;

public static class RefreshTokenRevocation
{
    private const int MaxConflicts = 5;

    /// <summary>
    /// Revokes every active refresh token in <paramref name="scope"/> and saves, together with any
    /// other pending identity change on the context. A token rotated meanwhile fails the save;
    /// the scope is then queried again so the successor is revoked too.
    /// <para>
    /// It ends only when a read made after a successful save finds nothing. Under SQL Server's
    /// default locking reads, a query that waited for a rotation can see the old token as revoked
    /// and miss the successor committed with it, so the first empty read is not conclusive.
    /// </para>
    /// </summary>
    /// <returns>How many tokens were revoked.</returns>
    public static async Task<int> RevokeActiveAsync(
        this IdentityAppDbContext idDb, Expression<Func<RefreshToken, bool>> scope, CancellationToken ct)
    {
        var revoked = 0;
        var conflicts = 0;
        var saved = false;

        while (true)
        {
            var active = await idDb.RefreshTokens
                .Where(scope)
                .Where(t => t.RevokedOn == null)
                .ToListAsync(ct);

            if (saved && active.Count == 0)
                return revoked;

            var now = DateTimeOffset.UtcNow;
            foreach (var token in active)
                token.RevokedOn = now;

            try
            {
                await idDb.SaveChangesAsync(ct);
                revoked += active.Count;
                saved = true;
            }
            catch (DbUpdateConcurrencyException ex)
                when (++conflicts < MaxConflicts && ex.Entries.All(e => e.Entity is RefreshToken))
            {
                foreach (var entry in ex.Entries)
                    await entry.ReloadAsync(ct);
            }
        }
    }
}
