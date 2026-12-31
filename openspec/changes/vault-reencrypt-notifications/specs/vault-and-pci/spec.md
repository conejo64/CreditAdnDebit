# Delta: vault-and-pci

## ADDED Requirements

### Requirement: Re-encryption MUST include notification destinations

A re-encryption batch SHALL migrate stored notification destinations to the active key as well as cards, whatever their delivery status, within the same batch limit and audit event. A destination that cannot be decrypted SHALL be left unchanged and SHALL NOT stop the batch. The documented check before retiring a key SHALL count both cards and notification destinations.

#### Scenario: Old key is retired after re-encryption

- GIVEN a pending notification encrypted under `k1`
- WHEN the active key is `k2`, re-encryption completes and `k1` is retired
- THEN the destination can still be decrypted to its original value

#### Scenario: Cards and notifications share the batch limit

- GIVEN two cards and two notifications under the old key
- WHEN a batch of three runs, and then another one
- THEN the first migrates three records, the second one, and a third batch reports zero

#### Scenario: Unreadable destinations

- GIVEN older destinations that are corrupt or whose key is no longer configured
- WHEN a re-encryption batch runs
- THEN those destinations do not change
- AND cards and readable destinations are migrated

#### Scenario: Audit

- WHEN a batch migrates notification destinations
- THEN one audit event counts them and contains no email, phone number or key material

#### Scenario: Rollback while two replicas re-encrypt the same record

- GIVEN a card or destination read by a batch under `k1`
- WHEN another replica moves it to `k2` and the first process goes back to `k1` before saving
- THEN the stored key id matches the stored ciphertext and the value can be decrypted
