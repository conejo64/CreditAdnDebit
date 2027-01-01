# Delta: event-integration-and-observability

## ADDED Requirements

### Requirement: Informational switch events MUST NOT move money
CardVault SHALL ignore `sw.tx.updated` without reporting an error. IsoSwitch SHALL NOT publish `switch.v1.*` events for issuer transactions.

#### Scenario: Status event arrives
- WHEN CardVault receives `sw.tx.updated`
- THEN no journal, hold or ledger row is created and no error is logged

#### Scenario: Issuer transaction completes
- WHEN an own card is authorized and captured
- THEN one hold and one `Clearing` entry exist after all events are consumed

### Requirement: Event failures MUST NOT log the payload
When a switch event fails, CardVault SHALL log its name, id, topic, partition, offset and error type, and SHALL NOT log its content.

#### Scenario: Failed event with card data
- WHEN an event containing track data or a PIN block fails
- THEN those values do not appear in the log
