# Tasks: Issuer authorization for own cards

The feature stays off until slice 7 is complete.

Rules for every slice: test first (observed RED), money paths on real PostgreSQL, one project at a time, independent review before merge. Generated migrations go in their own commit. Slices are chained PRs of about 400 authored lines; split one that grows beyond that.

## 1. Quiet and safe consumer (independent PR to `main`)

- [x] 1.1 `sw.tx.updated` is ignored without an error
- [x] 1.2 A failed event logs its metadata and never its content
- [x] 1.3 Correct the claim in `backend/README.md` that these events post ledger entries

## 2. CardVault: authorize and void

- [x] 2.1 Chain setup: CI trigger for chain branches
- [x] 2.2 Migration: `IssuerAuthorizations` and `IssuerAuthorizationOperations`
- [x] 2.3 Authorize: token and BIN, existing rules, over-limit record, hold, journal and result in one transaction; identity by operation id, not STAN/RRN
- [x] 2.4 Idempotency: repeated, concurrent, declined and reused ids
- [x] 2.5 Void: after approval, before arrival, and both at once

## 3. CardVault: capture, reverse and expiry

- [x] 3.1 Account lock in expiry and in the existing capture and release, one transaction per account, with race tests
- [x] 3.2 Capture: partial, above the pending amount, inactive or past expiry, repeated; accounting, statement and notification
- [x] 3.3 Reversal: full, after partial capture, after full capture, after expiry, repeated

## 4. CardVault: internal API and credential

- [ ] 4.1 Service token with internal audience and scope; rejected everywhere else
- [ ] 4.2 Internal endpoints; user and open-banking tokens rejected
- [ ] 4.3 Credential runbook: creation, rotation and revocation

## 5. IsoSwitch: authorize

- [ ] 5.1 Migration: `IssuerOperations`
- [ ] 5.2 `IIssuerAuthorizationClient`, options and startup validation; off by default
- [ ] 5.3 Issuer route before the registry; input rules including `mcc` and `countryCode`; token never stored or logged
- [ ] 5.4 Fail closed: `originalTraceId` field and `OwnBins`; every capture, reversal and reversal advice of an own card is rejected until slice 6
- [ ] 5.5 Key normalization, fingerprint and conflicts
- [ ] 5.6 Armed void, conditional state changes, timeout, late approval, uncertain save, and bounded publication
- [ ] 5.7 `IssuerOperationWorker`: restart, two instances, backoff, alert, and running while the feature is off

## 6. IsoSwitch: capture and reversal

- [ ] 6.1 Capture routed by its original; pending and retried when uncertain; `Failed` on 400 and 409
- [ ] 6.2 Reversal through the existing endpoint; `ReversalWorker` ignores issuer rows; reversal advice stays rejected
- [ ] 6.3 Existing behavior of the other routes does not change

## 7. End to end

- [ ] 7.1 Compose configuration and secret, with HTTPS between services
- [ ] 7.2 Simulator screen: card token, merchant category, country, original transaction and idempotency key
- [ ] 7.3 Both real services on temporary databases: approve, decline, capture, reverse, CardVault stopped mid-call, IsoSwitch restarted mid-call
- [ ] 7.4 Rollout and rollback runbook
