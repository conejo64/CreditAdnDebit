# Proposal: Record vault access in CardVault's audit log and show it

## Why

The Vault screen always reports that nobody accessed the vault. Two independent defects cause it:

| Finding | Location | Consequence |
| --- | --- | --- |
| The screen reads `eventName`, but the API returns `eventType` | `vault.component.ts` | The filter throws and the table stays empty. |
| Tokenize, detokenize, key rotation and re-encryption are only sent to Kafka or the outbox, never to CardVault's `AuditEvents` | `TokenVaultService` | `GET /api/audit/latest` cannot answer who read a card number, even with the screen fixed. |

The screen also filters the latest 20 events of any kind in the browser, so vault events disappear behind unrelated activity; it shows a fixed `SUCCESS` result; and it shows the same "no access" message when the request fails.

## Scope

- Persist one audit event per successful vault operation, in the same transaction as the operation.
- Let `GET /api/audit/latest` filter by event type prefix.
- Show those events, with actor and affected resource, and tell a load failure apart from an empty log.

## Out of scope

- Changing the existing Kafka and outbox events.
- Card issuance, which stores the card number without going through `TokenVaultService`. It is audited as `issuer.card.issued`, without an actor.
- Recording rejected or failed attempts.
- Backfilling accesses made before this change.
