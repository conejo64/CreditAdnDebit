# Delta: identity-and-access

## ADDED Requirements

### Requirement: Internal issuer API MUST accept only the switch credential
CardVault's internal issuer endpoints SHALL require a short-lived service token with the internal audience and the scope `issuer:authorize`. That token SHALL NOT be accepted by any other endpoint. CardVault SHALL store only a hash of the client secret.

#### Scenario: Valid service token
- WHEN IsoSwitch calls with a valid service token
- THEN the request is processed

#### Scenario: Other tokens
- WHEN the caller uses a user token, an administrator token or an open-banking token
- THEN the request is rejected and nothing is stored

#### Scenario: Service token elsewhere
- WHEN the service token is used on another CardVault, IsoSwitch or IsoAudit endpoint
- THEN it is rejected

#### Scenario: Unsafe configuration
- WHEN the feature is on without a credential, or without HTTPS outside Development
- THEN IsoSwitch does not start
