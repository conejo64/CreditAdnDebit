# Proposal: Revoke sessions on account actions and keep reset tokens out of logs

## Why

Static review of `main` @ `930c12c` found three gaps in CardVault identity:

| Finding | Location | Consequence |
| --- | --- | --- |
| The raw password reset token is written to the log at warning level in every environment | `PasswordResetService.CreateTokenAsync` | Anyone who can read logs can take over an account while the token is valid (60 minutes). |
| Refresh does not check lockout, and an administrative block does not revoke refresh tokens | `RefreshTokenCommandHandler`, `AdminController.BlockUser` | A blocked user keeps renewing the session. |
| An administrative password reset does not revoke refresh tokens | `AdminController.ResetPassword` | A session opened with the old password survives the reset. |

## Scope

- Remove the reset token from log output.
- Revoke every active refresh token of the user on administrative block and administrative password reset.
- Reject refresh while the user is locked out.
- Ensure that a rotation and a concurrent rotation, revocation or logout never leave a live session behind.

## Out of scope

- Delivering the reset token by email. Today the log line is the only place the token surfaces, so self-service recovery has no delivery channel until one is implemented. Administrative reset remains available.
- Coordinating refresh between browser tabs.
- A sign-in with the old password that is already past the password check when an administrator resets it.
- Revoking access tokens already issued: they stay valid until they expire (`Jwt:AccessTokenMinutes`, 15 by default).
