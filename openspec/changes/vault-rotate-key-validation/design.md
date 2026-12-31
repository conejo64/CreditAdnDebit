# Design

- **Validate first.** The check runs before the settings row is read or created, so a rejected rotation writes nothing.
- **One source of truth.** `VaultCrypto` decides whether a key id is known, both for the check and for `SetActiveKeyId`.
- **Specific exception.** `UnknownVaultKeyException` derives from `InvalidOperationException`, so existing callers behave as before, and the rotate handler can turn only this case into a `400`.
