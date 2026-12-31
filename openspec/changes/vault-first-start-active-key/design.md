# Design

- **`VaultCrypto` provides the initial key.** It already resolves an empty `Vault:ActiveKeyId` and the legacy `PrimaryKeyId`, so the store does not repeat those rules.
- **Validate before storing.** A wrong first configuration leaves no row behind, so correcting it is enough to start.
- **Stored key wins.** Once the row exists, configuration does not change the active key.
