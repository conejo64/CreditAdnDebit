## ADDED Requirements

### Requirement: Check cancellation before connector dispatch

IsoSwitch MUST check the authorization request's cancellation token immediately after outbound event publication and before invoking the connector. If cancellation is observable at this checkpoint, it MUST NOT invoke the connector for that attempt. This cooperative check does not make cancellation and dispatch atomic.

#### Scenario: Cancellation occurs while publishing the outbound event

- **WHEN** the request is cancelled during outbound event publication and the publisher returns without propagating cancellation, with cancellation observable at the pre-dispatch checkpoint
- **THEN** the authorization stops before invoking the connector
- **AND** it MUST NOT report an approved or declined result for that attempt
- **AND** the existing transaction and audit evidence are not deleted
