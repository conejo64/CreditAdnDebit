# Design: Issuer authorization for own cards

## Flow

```text
POS/API -> IsoSwitch: authorize(cardToken, amount, mcc, country, Idempotency-Key)
           IsoSwitch: save transaction PENDING + void armed         (one commit)
           IsoSwitch -> CardVault: authorize(id = Idempotency-Key)
                        CardVault: lock account, save result row, decide, save hold + journal (one commit)
           IsoSwitch: save outcome + disarm void                    (one commit)
POS/API <- IsoSwitch: approved / declined

No answer in time -> IsoSwitch answers DECLINED 91; the armed void runs until CardVault confirms it.
```

## Decisions

### D1. Synchronous HTTP, not Kafka

The caller is waiting for a decision. HTTP gives a deadline and a direct answer; request/reply over Kafka needs correlation state in memory and `SwitchEventPublisher` swallows publication errors. Kafka stays informational: `sw.tx.updated` is still published and moves no money. IsoSwitch MUST NOT publish `switch.v1.*` events for issuer transactions, because CardVault would post them twice.

### D2. A separate port, not an `IAcquirerConnector`

`ConnectorRegistry` replaces any connector with the simulator when `Iso:ForceSimulator` is on or, outside commercial mode, when the connector is unknown. The reversal handler also trusts only `SIMULATOR` answers. Handlers therefore branch **before** touching the registry and use `IIssuerAuthorizationClient`.

| Operation | What selects the issuer route |
| --- | --- |
| Authorize | `RoutingRulesV2` resolves the BIN to `CARDVAULT` |
| Capture | The original transaction is `CARDVAULT`, whatever the current rules say |
| Reversal | The original transaction is `CARDVAULT` |
| Reversal advice | Never. Rejected when the original is `CARDVAULT`; use reversal |

Mismatches are rejected before calling anyone: `cardToken` on another route, a capture whose BIN resolves to `CARDVAULT` without an issuer original, or a capture whose BIN differs from its original's. 

A missing rule must not let the simulator approve or capture an own card, even when the caller omits the token or the original. `IssuerAuthorization:OwnBins` lists the issued BINs independently of the rules: an authorization or capture for one of them that does not take the issuer route is rejected. The declared BIN may be wrong, so the start of the PAN and of track 2 is compared too, and a declared BIN shorter than a listed one counts as own. The list applies while the feature is off, and is mandatory to turn it on.

### D3. Card identified by vault token

`CardEntity.PanToken` is unique, and commercial mode already rejects PAN. CardVault resolves the token to card and account and checks that the card's BIN matches the request. IsoSwitch does not persist or log the token: later operations use only the authorization id.

### D4. The idempotency key is the operation id

Each operation uses the caller's UUID `Idempotency-Key`, normalized to lowercase, as its id and primary key in both services. An id belongs to one operation: reusing it for another type, transaction or content is a conflict (409).

Both services compare a fingerprint of the request. IsoSwitch leaves the card token out of its fingerprint, because it must not store anything derived from it; CardVault includes the token, so a repeated id with another token is answered with the first result by IsoSwitch and never reaches a second card.

Declines are stored too, so a retry cannot turn a decline into an approval. A repeated request whose original is still running returns its current state and starts nothing. Other routes keep today's idempotency behavior.

### D5. The next step is stored before asking

New IsoSwitch table `IssuerOperations`: `OperationId` (PK), `AuthorizationId`, `TraceId`, `Type`, `Fingerprint`, `State`, `Attempts`, `NextAttemptOn`, `LastErrorCode`. It holds no card data.

**Authorization: uncertain means void**

| State change | Who | Effect |
| --- | --- | --- |
| `Armed -> Settled` | Request handler, with the outcome | CardVault's answer stands |
| `Armed -> Voiding` | Handler on timeout or error, or worker once the deadline passes | Transaction is `DECLINED`, code `91` (`96` on 400 or 409) |
| `Voiding -> Voided` | Worker, after CardVault confirms | No hold remains |

**Capture and reversal: uncertain means retry**

| State change | Who | Effect |
| --- | --- | --- |
| `Sending -> Settled` | Handler or worker, with a definite answer | Final outcome |
| `Sending` stays | Handler or worker, without one | Answered as `PENDING`; retried with the same id |
| `Sending -> Failed` | Handler or worker, on 400 or 409 | Not retried; alert; answered as `IN_DOUBT` until an operator resolves it |

Changes are conditional updates, so only one side wins. If the worker wins, a late approval is not returned. A crash at any point ends in a void or a retry.

**If saving the outcome fails**, the commit may still have happened. The handler tries `Armed -> Voiding`:

- It changes the row: answer `91`.
- It changes nothing: read the row and return what is stored.
- The database does not answer: return an error (503), never `91` or an approval. The caller repeats the same key.

The void deadline is longer than the HTTP timeout: 10 s against 2 s, both configurable; startup rejects any other order. Nothing is published to Kafka between arming and saving the outcome, and the publication afterwards is limited to 1 s, because the publisher has no timeout today.

### D6. CardVault accepts a void that arrives first

New table `IssuerAuthorizations`: id (PK), fingerprint, account, card, hold, amount, status (`Approved`, `Declined`, `Voided`), response code. Account and card are empty for an unknown token and for a void that arrives first. `IssuerAuthorizationOperations` holds captures and reversals.

Order inside the authorization: resolve the token, lock the account, insert the row, decide, save hold and journal. Inserting first could deadlock through the foreign key to the account. If void and authorization cross, PostgreSQL makes the second insert wait and then fail:

- Void first: it leaves a `Voided` row, and the late authorization rolls back and is declined.
- Authorization first: the void rolls back its insert, locks the account, reads the committed row and releases its hold.

Only a violation of that primary key means "duplicate". Any other constraint error is a failure. The loser always rolls back before reading.

### D7. One lock, and one identity, for every hold

Issuer authorize, capture, reverse and void take the existing account row lock (`SELECT ... FOR UPDATE`), then reload the hold from the database. Expiry and the existing `CaptureAsync`/`ReleaseAsync` do not lock today, so an expiry could overwrite a capture. They adopt the same lock. Expiry uses one transaction per account, because it is started both by the worker and by a command and two runs could deadlock.

**What is reused.** `RiskDecisionService` rules do not change. The core of `HoldService.AuthorizeAsync` is reused with these differences: the caller holds the lock, no Kafka response is published on decline, over-limit use is still recorded, and its replay lookup is skipped. That lookup returns any hold with the same account, network, STAN and RRN as approved, before the risk rules; here only the operation id means "repeated".

**Identity.** Holds are found by authorization id, never by STAN/RRN. Those remain for the journal, whose unique key is network, MTI, STAN and RRN:

| Field | Value |
| --- | --- |
| Network | `CARDVAULT` |
| MTI | `0100` authorize, `0200` capture, `0400` reversal and void |
| STAN | From the caller; the original's for reversal and void |
| RRN | Generated by CardVault per operation: 12 random characters |

Velocity rules read `TxnJournal`, so approved and declined attempts write their `Authorization` row in the same transaction, after the decision. An unknown token has no account and writes only its `IssuerAuthorizations` row.

### D8. Captures go forward, authorizations go back

| Case | Result |
| --- | --- |
| Capture up to the pending amount | `Clearing` entry; several partial captures allowed |
| Capture above the pending amount | Declined, nothing posted |
| Capture of an expired, released or voided hold | Declined. A hold is expired from `ExpiresOn`, even before the worker sweeps it |
| Reversal of a hold without captures | Released in full |
| Reversal after a partial capture | Only the pending amount is released |
| Reversal after a full capture | Declined; that is a refund |
| Reversal of an expired or already released hold | Accepted, nothing to release |

Only an authorization with status `CONFIRMED` can be captured or reversed. Any other original (a capture, a declined, pending or voided authorization) is rejected without calling CardVault.

A capture has the effects a posted purchase has today: ledger entry, its accounting entry, open statement recalculation and customer notification. The current capture path skips the accounting entry; the new one must not. Ledger, accounting, hold and journal are one transaction; statement and notification follow and cannot undo it. The posting date is CardVault's clock when it first accepts the capture.

`ReversalWorker` must ignore `CARDVAULT` rows: it sends fixed terminal data and marks any answer as reversed.

### D9. Retries never give up silently

`IssuerOperationWorker` claims rows with a lease, safe for several instances, and backs off up to 5 minutes. After 10 attempts it raises a metric and an error log with the operation id, and keeps retrying. It runs even when the feature is off, so a rollback leaves no open voids.

### D10. Service credential

CardVault exposes `/api/internal/issuer-authorizations`. IsoSwitch obtains a short-lived `client_credentials` token with the scope `issuer:authorize` and its own audience (`<audience>:internal`), the pattern already used for MFA-pending tokens. User tokens and open-banking tokens are rejected there, and this token is rejected everywhere else. The token endpoint is `/api/internal/token`. CardVault reads the client id and up to two secret hashes from configuration (two allow rotation without downtime); it does not use the open-banking client table. The secret is random, at least 32 bytes, and is mounted as a compose secret in IsoSwitch only. HTTPS is mandatory outside Development.

| CardVault answers | Authorization | Capture, reversal |
| --- | --- | --- |
| 200 | Its decision | Its decision |
| 400, 409 | `DECLINED` with code `96`, void; error log | `Failed`, alert |
| 401, 403, 408, 429, 5xx, no answer | `DECLINED` with code `91`, void | Retry |

A 400 or 409 to an authorization cannot prove that no hold exists, so it is voided too. The code is stored once: a repeated key returns the same one. **A void never stops retrying**, whatever the answer; 400 and 409 raise the alert at once. A void carries only the id, so other content is never a conflict.

### D11. Input rules on the issuer route

- Amount above zero with at most two decimals (the existing conversion truncates silently).
- Currency `840` or `USD`. Accounts have no currency field, so any other would be posted as dollars.
- `mcc` and `countryCode` are mandatory on authorize. Without them the blocked-merchant and blocked-country rules are skipped, not failed. `countryCode` is two letters (ISO 3166-1 alpha-2): the rules compare text, so another format would bypass a block. `mcc` is four digits and `stan` six.
- The BIN must equal the one stored on the card.
- No PAN, track 2, PIN block or `emvTlv`; EMV data can carry the PAN and track 2 (tags 5A and 57).

### D12. Contract between the services

Base path `/api/internal`. JSON in camelCase. `{id}` is the authorization id and `{operationId}` the capture or reversal id, both UUID.

| Call | Body | 200 answer |
| --- | --- | --- |
| `POST /token` | `clientId`, `clientSecret` | `accessToken`, `expiresIn` (seconds) |
| `POST /issuer-authorizations/{id}` | `cardToken`, `bin`, `amount`, `mcc`, `countryCode`, `merchantId`, `terminalId`, `stan` | `decision`, `responseCode` |
| `POST /issuer-authorizations/{id}/void` | none | `status`: always `VOIDED`; no hold remains pending |
| `POST /issuer-authorizations/{id}/captures/{operationId}` | `amount`, `stan` | `decision`, `responseCode` |
| `POST /issuer-authorizations/{id}/reversals/{operationId}` | none | `decision`, `responseCode`, `releasedAmount` |

`decision` is `APPROVED` or `DECLINED`. 400 is an invalid request, 409 an id reused with other content.

| Code | Meaning |
| --- | --- |
| `00` | Approved |
| `12` | Reversal of a fully captured authorization |
| `13` | Capture above the pending amount |
| `25` | Unknown, declined or voided authorization, or capture of an inactive hold |
| others | From the existing risk rules |

If a void ever finds captures, it releases only what is pending and raises an error log: the switch voids only authorizations it never confirmed, so this should not happen.

## Alternatives rejected

| Alternative | Why not |
| --- | --- |
| Add account and amount to `sw.tx.updated` | CardVault would hear about the purchase after it was approved |
| Approve when CardVault is down | Allows spending over the limit and on blocked cards |
| Void only after a timeout | A crash between the call and the void leaves a hold for 72 hours |
| Send the PAN | Puts it in another service; commercial mode forbids it |

## Rollout and rollback

1. Deploy CardVault, then IsoSwitch, with the feature off. Migrations only add tables.
2. Create the credential, add the `CARDVAULT` rule for one test BIN, turn the feature on.
3. Rollback: turn it off. New purchases are declined; captures and reversals of existing holds keep working and pending work drains. Do not remove the tables or the worker while `IssuerOperations` has unfinished rows.

## Business rules (approved by the owner on 2026-12-31)

- With CardVault down, own cards are **declined**.
- A capture after the hold expires (72 h unless the policy says otherwise) is **declined**.
- A capture **cannot exceed** the authorized amount, so no tips above it.
