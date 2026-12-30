# Design

- **Same save as the operation.** The event is added to the change tracker before the `SaveChangesAsync` that already commits the operation. If the audit row cannot be stored, detokenization fails and the card number is not returned.
- **One event factory.** `AuditService.CreateEvent` builds the row (payload, hash, timestamp) for both `WriteAsync` and the vault, so both keep the same shape.
- **Event types.** `vault.tokenize`, `vault.detokenize`, `vault.key.rotated` and `vault.reencrypt.batch`. The `vault.` prefix is what the screen asks for.
- **Filter on the server.** `eventTypePrefix` is optional; without it the endpoint answers as before.
- **Bounded trace id.** `X-Request-Id` is chosen by the caller and has no length limit, while the column holds 64 characters. The factory shortens it, so a long header cannot make vault operations fail.
- **No schema change.** The existing `AuditEvents` table is used.
- **Payload.** Token, masked PAN, BIN, key id, actor and counts. Never the PAN, the expiry or key material.
