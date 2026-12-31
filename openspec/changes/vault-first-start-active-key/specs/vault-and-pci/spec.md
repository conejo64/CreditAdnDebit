# Delta: vault-and-pci

## ADDED Requirements

### Requirement: The first start MUST use the configured active key

When no active key is stored, the system SHALL store the active key resolved from configuration. If that key is not among the configured keys, startup SHALL fail and nothing SHALL be stored. Once a key is stored, it SHALL take precedence over configuration.

#### Scenario: New installation without a key named k1

- GIVEN an empty database and `k3` as the only configured key and the active one
- WHEN CardVault starts
- THEN `k3` is stored as the active key and used for encryption

#### Scenario: New installation with several keys

- GIVEN an empty database, keys `k1` and `k3`, and `k3` configured as active
- WHEN CardVault starts
- THEN `k3` is stored as the active key

#### Scenario: Configured active key does not exist

- GIVEN an empty database and an active key id that is not among the configured keys
- WHEN CardVault starts
- THEN startup fails naming that key id and nothing is stored
- AND CardVault starts once the configuration is corrected

#### Scenario: Configuration changes after the first start

- GIVEN `k1` is stored as the active key
- WHEN CardVault starts with `k3` configured as active
- THEN `k1` remains the active key
