# Design

- **One revocation helper.** `RefreshTokenRevocation.RevokeActiveForUserAsync` marks the user's non-revoked tokens on the tracked context and leaves saving to the caller. Token-based reset keeps committing the used reset token and the revocation in a single save.
- **Block order and the known race.** Lockout is persisted before revocation. A refresh already in flight can still commit one successor token after the revocation query ran. After a block, the lockout check rejects that successor, but it becomes usable again if the user is unblocked before it expires. After an administrative password reset no lockout applies, so that successor keeps rotating. Closing this needs optimistic concurrency on refresh tokens, the same mechanism as concurrent rotation, and is left to that follow-up change.
- **Lockout rejects without revoking.** Lockout also happens automatically after failed logins. Refresh answers the generic 401 and leaves the token untouched, so the API does not destroy a session because of someone else's failed logins. The Angular client still logs out on a 401 from refresh, which revokes the token; that client behaviour is unchanged here. Reuse detection still runs first.
- **Unblocking does not restore sessions.** Tokens revoked by a block stay revoked; the user signs in again.
- **No schema change.** Existing columns are sufficient.
- **Reuse audit noise.** A client that presents a token revoked by a block or reset is recorded as `auth.refresh.reuse_detected`, as already happens after logout. Correlate it with the preceding `admin.user.*` event.
