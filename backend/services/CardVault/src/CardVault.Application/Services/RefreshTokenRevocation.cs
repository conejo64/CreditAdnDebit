using CardVault.Infrastructure.Identity.Auth;
using Microsoft.EntityFrameworkCore;

namespace CardVault.Application.Services;

public static class RefreshTokenRevocation
{
    /// <summary>
    /// Marks every active refresh token of the user as revoked on the tracked context.
    /// The caller saves, so the revocation can commit together with related identity changes.
    /// </summary>
    public static async Task RevokeActiveForUserAsync(this IdentityAppDbContext idDb, string userId, CancellationToken ct)
    {
        var active = await idDb.RefreshTokens
            .Where(r => r.UserId == userId && r.RevokedOn == null)
            .ToListAsync(ct);

        var now = DateTimeOffset.UtcNow;
        foreach (var token in active)
            token.RevokedOn = now;
    }
}
