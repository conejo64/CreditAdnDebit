# Delta: identity-and-access

## ADDED Requirements

### Requirement: Reset tokens MUST NOT reach logs

The system SHALL NOT write a raw password reset token, or its hash, to any log at any level or environment.

#### Scenario: Recovery is requested for a registered email

- GIVEN a registered user
- WHEN a password reset token is created
- THEN no log entry contains the raw token or its hash
- AND the token is still persisted only as a hash

### Requirement: Account actions MUST end existing sessions

The system SHALL revoke all active refresh tokens of a user when an administrator blocks the user or resets the user's password. Other users' tokens SHALL be unaffected.

#### Scenario: Administrator blocks a user

- GIVEN a user with active refresh tokens
- WHEN an administrator blocks the user
- THEN every active refresh token of that user is revoked
- AND those tokens remain unusable after the user is unblocked

#### Scenario: Administrator resets a password

- GIVEN a user with active refresh tokens
- WHEN an administrator resets the password successfully
- THEN every active refresh token of that user is revoked

#### Scenario: Password reset is rejected by policy

- GIVEN a user with active refresh tokens
- WHEN an administrator submits a password that violates the policy
- THEN the tokens remain active

### Requirement: Refresh MUST honour lockout

The system SHALL reject a refresh with the generic `401 Unauthorized` while the user is locked out, and SHALL NOT issue or revoke tokens on that path.

#### Scenario: Locked-out user presents an active refresh token

- GIVEN a locked-out user with an active refresh token
- WHEN the token is presented to the refresh endpoint
- THEN the response is the generic `401 Unauthorized`
- AND no new token is issued
- AND the presented token is not revoked

### Requirement: Concurrent use of a refresh token MUST have one winner

The system SHALL let at most one of several concurrent operations on the same refresh token succeed. After a revocation or logout completes, no token descending from the revoked one SHALL be active. Logout of a legacy session that predates token families is exempt: it revokes only the presented token.

#### Scenario: Two refreshes present the same token at once

- GIVEN an active refresh token
- WHEN two refresh requests present it concurrently
- THEN at most one receives a new session
- AND the other receives the generic `401 Unauthorized`
- AND the token family is revoked and the reuse is audited

#### Scenario: A refresh races with a revocation

- GIVEN an active refresh token
- WHEN a refresh and a revocation of the user's sessions run concurrently
- THEN no active token remains once both complete

#### Scenario: Logout races with a refresh

- GIVEN an active refresh token
- WHEN a refresh and a logout present it concurrently
- THEN no active token of that family remains once both complete
- AND the user's sessions in other families are unaffected
