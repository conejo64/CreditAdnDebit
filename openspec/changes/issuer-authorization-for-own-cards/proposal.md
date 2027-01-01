# Proposal: Let CardVault authorize the cards it issues

**Status:** Business rules approved on 2026-12-31. Nothing is implemented.

## Why

IsoSwitch approves REST transactions without asking the issuer. Reproduced on 2026-12-31 against running services: an authorization and a capture of 25.50 both returned `APPROVED`, and CardVault stored no journal row, hold or ledger entry.

- Nobody checks card state, account state, available credit or risk rules.
- `sw.tx.updated` carries no account or amount, so CardVault cannot post it. It is logged as an error and lost.
- An approved purchase never reaches the cardholder's balance.

## What changes

- Cards issued by CardVault are routed to a new issuer route, `CARDVAULT`. IsoSwitch asks CardVault **before** answering, and CardVault places the hold in the same transaction as the decision.
- The card is identified by its vault token (`cardToken`), never by PAN.
- Captures and reversals of those authorizations are applied by CardVault, exactly once, against the original hold.
- When CardVault does not answer in time, the purchase is declined (`91`) and any hold it may have placed is voided, even after a crash.
- CardVault stops treating `sw.tx.updated` as a failure and stops logging full event payloads.

## Scope

REST `authorize`, `capture` and `reversal` for own cards, in US dollars, without PIN.

## Out of scope

| Item | Why |
| --- | --- |
| Cards of other issuers | They keep the current connector path. Completing it needs a real network and certification. |
| PIN on own cards | The encrypted PIN block is compared today as if it were the PIN. Needs HSM translation first; until then these requests are declined. |
| Refunds, and captures without a prior authorization | Separate operations with their own rules. |
| TCP ISO 8583 listener | Not registered today. Its events carry track 2 and PIN block; that must be removed before enabling it. |
| Purchase simulator and `switch.v1.*` handlers | Demo path with its own defects (property casing, journal saved before the ledger). |
| TLS handshake without timeout in `TcpIsoClient` | Acquirer path only; the issuer route does not use it. |

## Impact

- **Money, authentication and a database migration in both services**: high risk. Each slice needs PostgreSQL proof and an independent review.
- API: `authorize` gains optional `cardToken`, `mcc` and `countryCode`; `capture` gains optional `originalTraceId`. These, and a UUID `Idempotency-Key`, are mandatory on the issuer route. Other callers are unaffected.
- Off by default (`IssuerAuthorization:Enabled=false`). While off, new own-card purchases are declined, never sent to the simulator; existing holds can still be captured and reversed.
- Independent of [debit-pilot-reliability](../debit-pilot-reliability/proposal.md) T3: no money movement here depends on Kafka.
