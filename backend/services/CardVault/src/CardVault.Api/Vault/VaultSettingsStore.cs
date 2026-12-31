using CardVault.Infrastructure.Persistence;
using CardVault.Infrastructure.Persistence.Vault;
using Microsoft.EntityFrameworkCore;

namespace CardVault.Api.Vault;

public sealed class VaultSettingsStore
{
    private readonly CardVaultDbContext _db;
    private readonly VaultCrypto _crypto;

    public VaultSettingsStore(CardVaultDbContext db, VaultCrypto crypto)
    {
        _db = db;
        _crypto = crypto;
    }

    public async Task<VaultSettingsEntity> GetAsync(CancellationToken ct)
    {
        var s = await _db.VaultSettings.OrderBy(x => x.UpdatedOn).FirstOrDefaultAsync(ct);
        if (s is not null) return s;

        // First start: the configured key becomes the stored one, which wins from then on.
        // Checked before storing, so a wrong configuration can be corrected without touching the database.
        var initialKeyId = _crypto.ActiveKeyId;
        _crypto.EnsureKnownKey(initialKeyId);

        s = new VaultSettingsEntity
        {
            Id = Guid.NewGuid(),
            ActiveKeyId = initialKeyId,
            UpdatedOn = DateTimeOffset.UtcNow,
            LastReencryptUpdated = 0
        };
        _db.VaultSettings.Add(s);
        await _db.SaveChangesAsync(ct);
        return s;
    }

    public async Task<string> GetActiveKeyIdAsync(CancellationToken ct)
    {
        var s = await GetAsync(ct);
        return s.ActiveKeyId;
    }

    public async Task<VaultSettingsEntity> SetActiveKeyIdAsync(string keyId, string actor, CancellationToken ct)
    {
        var s = await GetAsync(ct);
        s.ActiveKeyId = keyId;
        s.UpdatedOn = DateTimeOffset.UtcNow;
        s.LastReencryptStatus = "rotated";
        await _db.SaveChangesAsync(ct);
        return s;
    }

    public async Task UpdateReencryptStateAsync(string status, int updated, CancellationToken ct)
    {
        var s = await GetAsync(ct);
        s.LastReencryptRunOn = DateTimeOffset.UtcNow;
        s.LastReencryptUpdated = updated;
        s.LastReencryptStatus = status;
        s.UpdatedOn = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }
}