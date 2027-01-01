# Delta: iso-switch-processing

## MODIFIED Requirements

### Requirement: ISO 8583 Transaction Handling
The system SHALL expose switch APIs that build, send, parse, and persist ISO 8583 transaction activity, routing operational traffic for cards of other issuers through real acquirer network connectors (e.g., `BanredConnector`, `DatafastConnector`) rather than simulators. Traffic for cards issued by CardVault SHALL be decided by CardVault and SHALL NOT be sent to a connector or simulator.

#### Scenario: Authorization requests become tracked transactions
- WHEN a caller submits an authorization request for a card of another issuer
- THEN IsoSwitch builds the ISO message, persists the transaction state, sends the message through the selected real acquirer network connector (e.g., `BanredConnector` or `DatafastConnector`), and records the response outcome

#### Scenario: Utility endpoints support diagnostics
- WHEN an operator uses ISO build or parse utilities
- THEN IsoSwitch returns diagnostic message representations without bypassing the platform’s formatting rules

### Requirement: Idempotent Transaction Processing
The system MUST preserve idempotent behavior for retried switch requests. On the issuer route, an idempotency key SHALL identify one operation, and reusing it for another type, transaction or content SHALL be a conflict. A different card token alone cannot be detected by IsoSwitch, which does not store it: the first result SHALL be returned and the second card SHALL NOT be charged.

#### Scenario: Replayed idempotency key returns existing outcome
- WHEN a caller retries a supported API request with the same idempotency key and transaction type
- THEN IsoSwitch returns the previously persisted transaction outcome instead of executing the workflow twice

#### Scenario: Issuer key reused with other content
- WHEN an issuer request reuses a key with another amount or for another operation
- THEN the caller receives a conflict (409) and CardVault is not called

#### Scenario: Same UUID in another case
- WHEN the key is repeated with uppercase letters
- THEN it is treated as the same key

## ADDED Requirements

### Requirement: Own cards MUST be authorized by the issuer
IsoSwitch SHALL obtain CardVault's decision before answering an authorization on the `CARDVAULT` route, and SHALL return that decision and response code. It SHALL NOT approve such a request by any other means.

#### Scenario: CardVault approves
- WHEN CardVault approves an authorization
- THEN the caller receives `APPROVED` with code `00`
- AND the transaction is `CONFIRMED`

#### Scenario: CardVault declines
- WHEN CardVault declines for insufficient credit
- THEN the caller receives `DECLINED` with code `51`

#### Scenario: Simulator is forced
- GIVEN `Iso:ForceSimulator` is enabled
- WHEN a request resolves to the `CARDVAULT` route
- THEN CardVault decides and the simulator is not called

#### Scenario: Feature is off
- GIVEN issuer authorization is disabled
- WHEN an authorization resolves to the `CARDVAULT` route
- THEN it is declined with code `91`
- AND captures, reversals and voids of existing authorizations still work

#### Scenario: Token without an issuer route
- WHEN a request carries `cardToken` and resolves to another route
- THEN it is rejected and no connector is called

#### Scenario: Capture after the rule was removed
- GIVEN an issuer authorization whose routing rule no longer exists
- WHEN it is captured
- THEN CardVault receives the capture and no connector is called

#### Scenario: Own BIN without an issuer route
- GIVEN an own BIN whose routing rule is missing
- WHEN an authorization arrives without `cardToken`, or a capture without `originalTraceId`
- THEN it is rejected and no connector is called

#### Scenario: Own card number under another BIN
- WHEN a request declares another BIN but its PAN or track 2 starts with an own BIN
- THEN it is rejected and no connector is called

#### Scenario: Reversal advice for an issuer authorization
- WHEN a reversal advice refers to an issuer authorization
- THEN it is rejected and no connector is called

### Requirement: Issuer requests MUST be complete and carry no card secrets
Requests on the issuer route SHALL carry a UUID `Idempotency-Key`, an amount above zero with at most two decimals and US dollar currency. Authorizations SHALL carry `cardToken`, `mcc` and `countryCode`, and captures SHALL carry `originalTraceId`. Requests with PAN, track data, PIN block or EMV data SHALL be rejected. IsoSwitch SHALL NOT persist or log the card token.

#### Scenario: Invalid request
- WHEN a mandatory value is missing or invalid, or a card secret is present
- THEN the request is rejected before anything is stored or sent

#### Scenario: Country in another format
- WHEN `countryCode` is numeric or has three letters
- THEN the request is rejected

#### Scenario: Token does not leave the request
- WHEN an authorization completes
- THEN the token does not appear in transactions, audit, events or logs

### Requirement: An unanswered authorization MUST be declined and voided
When CardVault gives no definite answer in time, IsoSwitch SHALL answer `DECLINED` with code `91` and SHALL void the authorization in CardVault, retrying until it is confirmed. The obligation to void SHALL be stored before CardVault is called.

#### Scenario: Timeout after the hold was placed
- GIVEN CardVault places a hold and its answer is lost
- WHEN the timeout expires
- THEN the caller receives code `91`
- AND the hold is released

#### Scenario: Crash during the call
- GIVEN IsoSwitch stops after calling CardVault
- WHEN it starts again and the deadline has passed
- THEN the authorization is voided

#### Scenario: Late approval
- GIVEN the void has already started
- WHEN CardVault's approval arrives
- THEN it is not returned as approved

#### Scenario: Outcome was saved but not confirmed
- GIVEN the approval was committed and the confirmation was lost
- WHEN the handler checks the stored state
- THEN the caller receives the stored approval, not code `91`

#### Scenario: Own database unavailable
- WHEN IsoSwitch cannot tell whether the outcome was saved
- THEN the caller receives an error, neither an approval nor code `91`

#### Scenario: Kafka is down
- WHEN Kafka does not respond during an authorization
- THEN the decision is still returned within the time limit

#### Scenario: CardVault rejects the void
- WHEN CardVault answers a void with 400 or 409
- THEN an alert is raised and retries continue

#### Scenario: CardVault stays down
- WHEN the void has failed 10 times
- THEN an alert metric is raised and retries continue

### Requirement: Issuer captures and reversals MUST complete exactly once
IsoSwitch SHALL send captures and reversals of an issuer authorization to CardVault, identified by the original transaction. An uncertain result SHALL be reported as `PENDING` and retried with the same id until CardVault gives a definite answer.

#### Scenario: Lost capture answer
- GIVEN CardVault posts a capture and its answer is lost
- WHEN IsoSwitch retries
- THEN the transaction ends `CAPTURED`
- AND only one ledger entry exists

#### Scenario: Original is not an issuer authorization
- WHEN a capture or reversal on the issuer route refers to anything but a `CONFIRMED` issuer authorization
- THEN it is rejected and CardVault is not called

#### Scenario: CardVault rejects the operation
- WHEN CardVault answers a capture or reversal with 400 or 409
- THEN retries stop, an alert is raised and the operation is reported as `IN_DOUBT`

#### Scenario: Scheduled reversal worker
- WHEN `ReversalWorker` looks for pending work
- THEN it ignores issuer transactions
