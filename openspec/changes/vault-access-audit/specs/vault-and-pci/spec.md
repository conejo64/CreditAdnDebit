# Delta: vault-and-pci

## ADDED Requirements

### Requirement: Vault access MUST be recorded in CardVault's audit log

The system SHALL store one audit event in CardVault for every successful tokenize, detokenize, key rotation and re-encryption batch that updates records, in the same transaction as the operation. The event SHALL identify the actor and SHALL NOT contain the PAN, the expiry date or key material.

#### Scenario: Authorized user detokenizes a card

- GIVEN a tokenized card
- WHEN an authorized user detokenizes it
- THEN CardVault stores one `vault.detokenize` event with the actor, the token and the masked PAN
- AND the event does not contain the PAN or the expiry date

#### Scenario: The audit event cannot be stored

- WHEN the audit event of a detokenization cannot be persisted
- THEN the operation fails and the PAN is not returned

#### Scenario: The caller sends an oversized request id

- WHEN a vault request carries an `X-Request-Id` longer than the audit column
- THEN the operation succeeds and the event stores the shortened id

#### Scenario: Detokenization of an unknown token

- WHEN the token does not exist
- THEN no `vault.detokenize` event is stored

#### Scenario: Re-encryption finds nothing to update

- WHEN a re-encryption batch updates no records
- THEN no `vault.reencrypt.batch` event is stored

### Requirement: Audit queries SHALL support an event type prefix

`GET /api/audit/latest` SHALL accept an optional `eventTypePrefix`. The limit SHALL apply after filtering. Without the parameter the response SHALL be unchanged.

#### Scenario: Vault events are older than other activity

- GIVEN a vault event followed by more unrelated events than the requested limit
- WHEN the caller asks for the prefix `vault.`
- THEN the vault event is returned

### Requirement: The Vault screen SHALL show recorded accesses truthfully

The screen SHALL list the recorded vault events with date, actor, action and resource. It SHALL NOT report an empty log when the audit request failed.

#### Scenario: The audit request fails

- WHEN the audit request fails
- THEN the screen says that the log could not be loaded
- AND it does not say that there are no accesses
