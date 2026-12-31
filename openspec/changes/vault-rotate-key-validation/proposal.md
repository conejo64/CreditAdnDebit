# Proposal: Reject rotation to a vault key that is not configured

## Why

`TokenVaultService.RotateActiveKeyAsync` saves the new key id and its audit events before checking that the key exists. Rotating to a mistyped or not yet deployed key answers `500`, but leaves that key stored as active:

- Every later tokenization and re-encryption fails, because both load the stored key first.
- CardVault cannot start again: `VaultStartupInitializer` loads the same value.
- The audit log and the outbox record a rotation that never worked.

## Scope

- Check the key before changing anything, and answer `400 Bad Request` when it is not configured.

## Out of scope

- Repairing an installation that already stored an unknown key. Startup keeps failing on purpose rather than choosing a key by itself. Configure the missing key, or correct `ActiveKeyId` in `VaultSettings`.
- Checking that every instance has the key before rotating.
