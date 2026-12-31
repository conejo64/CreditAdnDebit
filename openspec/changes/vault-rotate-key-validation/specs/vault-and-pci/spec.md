# Delta: vault-and-pci

## ADDED Requirements

### Requirement: Rotation MUST only accept configured keys

The system SHALL reject a rotation to a key id that is not configured with `400 Bad Request`, before changing any state. The active key SHALL remain unchanged and no rotation event SHALL be recorded.

#### Scenario: Administrator rotates to an unknown key

- GIVEN an active vault key
- WHEN an administrator rotates to a key id that is not configured
- THEN CardVault answers `400 Bad Request`
- AND the stored active key does not change
- AND no rotation event is stored in the audit log or the outbox
- AND tokenization keeps working, also after a restart
