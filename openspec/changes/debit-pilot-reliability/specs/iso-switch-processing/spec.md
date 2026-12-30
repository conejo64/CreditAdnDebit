# ISO switch processing delta

## ADDED Requirements

### Requirement: Linked Debit Reversal Audit Evidence

IsoSwitch MUST retain distinct, correlated audit evidence for a debit authorization and its linked reversal without overwriting prior evidence, losing historical readability, or duplicating the same logical message on replay. Evidence MUST preserve existing authorization and sensitive-data masking controls.

#### Scenario: Linked reversal audit key

- WHEN a linked reversal lacks a valid nonempty UUID in Idempotency-Key
- THEN the API MUST return HTTP 400 before dispatch
- AND clients MUST reuse a key on retry and generate a different key for each distinct reversal
- AND conflicting evidence under the same key MUST NOT overwrite the first response

#### Scenario: Authorization and reversal share a correlation but not an audit identity

- GIVEN a recorded debit authorization
- WHEN IsoSwitch records the inbound response for its linked reversal
- THEN both inbound messages are retained and can be correlated to the original transaction
- AND an identical audit replay does not add or overwrite evidence
- AND permitted readers can still retrieve audit records written before the change

### Requirement: Debit Reversal Outcome Integrity

IsoSwitch MUST distinguish a confirmed debit reversal from a rejected or unconfirmed reversal and MUST durably prevent duplicate dispatch of the same logical reversal attempt. It MUST NOT claim a successful reversal without explicit acceptance under the applicable connector contract.

#### Scenario: Connector confirms reversal

- WHEN a connector explicitly accepts a debit reversal
- THEN the reversal is recorded as successful with its linked audit evidence
- AND a retry of the same logical attempt returns the persisted result without sending another reversal

#### Scenario: Connector rejects reversal

- WHEN a connector explicitly rejects a debit reversal
- THEN the rejection is recorded without changing the original financial outcome to reversed
- AND a successful reversal event is not emitted

#### Scenario: Reversal outcome is uncertain

- WHEN the response is missing or cannot establish a definitive outcome
- THEN the reversal remains traceable for reconciliation without being reported as successful
- AND a retry or concurrent request for the same logical attempt does not cause another dispatch

#### Scenario: Concurrent requests compete before dispatch

- WHEN equivalent authorized requests start concurrently for the same logical reversal
- THEN at most one dispatch occurs
- AND both callers refer to the same logical attempt and its pending or durable outcome
