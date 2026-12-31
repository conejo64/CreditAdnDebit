# Proposal: Start a new vault with the configured active key

## Why

On an empty database, `VaultSettingsStore` stores `k1` as the active key and ignores `Vault:ActiveKeyId`:

- With no key named `k1`, CardVault cannot start. `backend/deploy/.env.example` describes exactly that case: only `k3`, set as active. Correcting the configuration afterwards does not help, because `k1` is already stored.
- With `k1` also configured, CardVault starts but silently encrypts with `k1` instead of the configured key.

The rotation runbook also says that a rollback can be done by changing `Vault:ActiveKeyId`. The stored key overrides it, so that step does nothing.

## Scope

- Store the configured active key on the first start. If that key is not configured, fail without storing anything.
- Correct the rollback step and document how to recover an installation that already stored `k1`.

## Out of scope

- Letting configuration override a stored key. Rotation stays an audited operation.
- Repairing a stored unknown key automatically.
