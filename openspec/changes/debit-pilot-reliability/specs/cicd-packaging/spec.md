# CI and packaging delta

## ADDED Requirements

### Requirement: Supported .NET Runtime for Customer Pilot Artifacts

Customer-facing debit pilot artifacts MUST use a consistent .NET 10 LTS backend toolchain: SDK selection, project targets, compatible dependencies, CI SDK, and runtime images for CardVault, IsoSwitch and IsoAudit. The runtime upgrade MUST be independently reviewable from business behavior changes.

#### Scenario: A candidate is prepared for customer pilot delivery

- WHEN a candidate is prepared for a customer pilot
- THEN all three backend service artifacts use the approved .NET 10 LTS line
- AND current-candidate evidence covers startup, authentication, integration checks and container packaging through a permitted verification path
- AND a missing or stale verification result does not count as a passed pilot gate
