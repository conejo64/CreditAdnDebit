# Issuer service credential

IsoSwitch asks CardVault to authorize, capture and reverse purchases of own cards through `/api/internal/issuer-authorizations`. It identifies itself with a client id and a secret at `/api/internal/token` and receives a token that lasts 5 minutes. That token works only on the internal issuer API, and no other token works there.

CardVault knows only the SHA-256 hash of the secret. The secret itself lives in the secret store and is mounted in IsoSwitch only. Neither is ever committed.

## CardVault configuration

| Configuration key | Environment variable | Value |
|---|---|---|
| `IssuerApi:ClientId` | `IssuerApi__ClientId` | Name of the client, for example `isoswitch` |
| `IssuerApi:SecretHashes:0` | `IssuerApi__SecretHashes__0` | Hash of the current secret |
| `IssuerApi:SecretHashes:1` | `IssuerApi__SecretHashes__1` | Hash of the next secret, only during a rotation |
| `Auth:RateLimits:InternalToken:PermitLimit` | `Auth__RateLimits__InternalToken__PermitLimit` | Token requests per window and client IP, default 10 |
| `Auth:RateLimits:InternalToken:WindowSeconds` | `Auth__RateLimits__InternalToken__WindowSeconds` | Window, default 60 |

A blank hash counts as absent. With nothing configured, CardVault starts and rejects every token request. It does not start when only the client id or only the hashes are set, when there are more than two hashes, or when a hash is not 64 hexadecimal digits.

CardVault reads these values at startup: restart it after each change.

## Create

Run this on a trusted machine. The secret has 32 random bytes and goes to a file, not to the screen:

```bash
umask 077
openssl rand -base64 32 | tr -d '\r\n' > issuer-secret
sha256sum < issuer-secret | cut -d' ' -f1
```

1. Put the printed hash in `IssuerApi__SecretHashes__0`, set `IssuerApi__ClientId`, and restart CardVault.
2. Store the content of `issuer-secret` in the secret store and mount it in IsoSwitch, without a line break at the end.
3. Delete the local file.

Outside Development the connection must use HTTPS: the secret and the tokens travel in it.

## Rotate without downtime

1. Create a new secret as above. Put its hash in the free position (`__0` or `__1`), keep the current one, and restart CardVault. Both secrets work.
2. Replace the secret in IsoSwitch and restart every instance.
3. Check that purchases of own cards are still authorized, and that CardVault does not log `Internal token request rejected`.
4. Remove the old hash and restart CardVault. The old secret no longer works.

## Revoke

If the secret may have leaked, do not wait for a rotation:

1. Remove its hash. If there is no other secret, remove the client id too. Restart CardVault.
2. Tokens already issued stay valid until they expire, at most 5 minutes and 30 seconds later. To cut them at once, stop CardVault for that time, or rotate the JWT key (see [jwt-asymmetric-keys.md](jwt-asymmetric-keys.md)), which also invalidates the access token of every user.
3. Create a new secret. Until IsoSwitch has it, purchases of own cards are declined, and pending voids, captures and reversals wait and are retried.
4. Review the operations of that period in `IssuerAuthorizations` and `IssuerAuthorizationOperations`.

## Problems

| Symptom | Cause |
|---|---|
| CardVault does not start and names `IssuerApi` | Incomplete or malformed configuration; the message says which part |
| `401` at `/api/internal/token` | Wrong client id or secret, a line break at the end of the secret, or nothing configured |
| `429` at `/api/internal/token` | Too many requests from one IP. Behind a proxy all callers share its IP |
| `401` at `/api/internal/issuer-authorizations` | Expired token, clocks more than 30 seconds apart, or a token that is not the service token |
