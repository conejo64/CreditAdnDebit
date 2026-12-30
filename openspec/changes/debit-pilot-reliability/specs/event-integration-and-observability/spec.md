# Event integration and observability delta

## ADDED Requirements

### Requirement: Durable Debit Switch Audit and State Events

IsoSwitch MUST persist audit and state events required by the selected debit authorization and reversal flow atomically with the local record that requires them, then deliver them asynchronously. Retries MUST preserve event identity, required ordering and applicable signing and trace contracts. Consumers MUST tolerate redelivery without duplicate business effects or audit evidence.

#### Scenario: Kafka is unavailable when a local record is committed

- WHEN IsoSwitch commits a covered authorization or reversal record while publication is unavailable
- THEN its corresponding event remains recoverable and its pending status is visible to authorized operators
- AND publication resumes after Kafka recovers without rerunning the transaction

#### Scenario: Local transaction fails or delivery is repeated

- WHEN the transaction containing the local record and event rolls back
- THEN that event is not published
- AND when the same committed event is redelivered, its business and audit effects are not applied twice

### Requirement: Visible and Controlled CardVault Producer Exhaustion

CardVault MUST distinguish exhausted producer outbox rows from ordinary pending rows, surface a sanitized reason and an alert, and support only authorized, audited re-drive that preserves the original event identity and does not repeat the originating operation.

#### Scenario: Producer retry budget is exhausted

- WHEN a CardVault outbox event reaches its retry limit
- THEN the event remains recoverable in a visible exhausted state with a sanitized diagnostic and an operator alert

#### Scenario: Re-drive is requested

- WHEN an authorized operator re-drives an exhausted event
- THEN the operation is audited and the event is eligible for delivery again with its original identity
- AND the originating domain action is not executed again
- AND an unauthorized operator cannot perform or trigger re-drive
