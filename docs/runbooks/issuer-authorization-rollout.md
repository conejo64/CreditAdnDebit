# Issuer authorization: rollout and rollback

With this feature on, IsoSwitch asks CardVault before approving a purchase of an own card. Design: `openspec/changes/issuer-authorization-for-own-cards/design.md`. Credential: [issuer-service-credential.md](issuer-service-credential.md).

## Before turning it on

1. **Databases.** Both services apply their migrations at startup outside Development. A database created with `EnsureCreated()` needs [manual steps](cardvault-migration-baseline.md).
2. **Accounting.** Confirm that CardVault has an active accounting mapping for `CLEARING_POSTED`. Without it, captures are posted to the card account but produce no accounting entry. Only Development seeds one.
3. **Country rules.** They must use two-letter codes. IsoSwitch sends only that format.
4. **Files.** Create these under `backend/deploy/secrets/`, which git ignores:

| File | Content |
| --- | --- |
| `issuer-client-secret` | The secret from the credential runbook, without a line break |
| `internal-ca.crt` | CA that signs the internal certificate |
| `cardvault-internal.crt`, `cardvault-internal.key` | Certificate for the host name `cardvault`, and its key |

Containers run as root today, so any file mode works. If they stop doing so, the key and the secret must be readable by the service user only.

To create an internal CA and a one-year certificate, on a trusted machine:

```bash
umask 077
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 1825 -subj "/CN=ZitronSystem internal CA" -keyout internal-ca.key -out internal-ca.crt
openssl req -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -subj "/CN=cardvault" -keyout cardvault-internal.key -out cardvault-internal.csr
printf 'subjectAltName=DNS:cardvault\nextendedKeyUsage=serverAuth\n' > san.ext
openssl x509 -req -in cardvault-internal.csr -CA internal-ca.crt -CAkey internal-ca.key -CAcreateserial -days 365 -extfile san.ext -out cardvault-internal.crt
```

Keep `internal-ca.key` offline. Note the certificate's expiry: once it passes, every own-card purchase is declined.

## Rollout

1. Set `ISSUER_SECRET_HASH` and `ISSUER_OWN_BIN` in `.env`, and leave `ISSUER_AUTHORIZATION_ENABLED=false`. Start with one test BIN. For more BINs, add `IssuerAuthorization__OwnBins__1` and so on.
2. Start with both compose files. From this moment those BINs can no longer reach the simulator or an acquirer.
3. As an administrator, send `POST /api/routing/rules/v2` to IsoSwitch with that BIN and a priority number lower than any other rule that includes it:

   ```json
   { "binStart": 411111, "binEnd": 411111, "priority": 1, "connectorId": "CARDVAULT", "enabled": true }
   ```
4. Set `ISSUER_AUTHORIZATION_ENABLED=true` and restart IsoSwitch.
5. Authorize, capture and reverse a small amount. Check the hold and the `Clearing` entry in CardVault, and that `IssuerOperations` has no unfinished rows.

## Watch

Unfinished work in the IsoSwitch database:

```sql
SELECT "Type", "State", count(*), min("NextAttemptOn"), max("Attempts")
FROM "IssuerOperations"
WHERE "State" IN ('ARMED', 'VOIDING', 'SENDING', 'FAILED')
GROUP BY "Type", "State";
```

| What you see | What to do |
| --- | --- |
| `VOIDING` or `SENDING` growing | CardVault does not answer. They finish by themselves within five minutes of its return |
| `FAILED` | CardVault rejected a capture or reversal. It is not retried: compare both services by operation id and correct it by hand |
| Purchases declined with `91` | CardVault down, wrong credential, expired certificate, or the feature is off |
| Purchases declined with `96` | The services disagree about a request; check versions and the IsoSwitch log |

## Rollback

1. Set `ISSUER_AUTHORIZATION_ENABLED=false` and restart IsoSwitch. New own-card purchases are declined. Captures and reversals of existing holds still work.
2. Leave both services and the credential running until the query above returns no `ARMED`, `VOIDING` or `SENDING` rows.
3. An earlier version does not know own cards: outside commercial mode it approves them in the simulator, and it sends captures and reversals of open authorizations there too. Before going back to one:
   - Block those BINs before they reach IsoSwitch, at the gateway or at the merchants' channel.
   - Wait until CardVault has no active hold from this feature. The query below must return 0. Capture or reverse them, or let them expire (72 hours unless the policy says otherwise).
4. Go back to the earlier version. Keep the tables.

```sql
SELECT count(*)
FROM "IssuerAuthorizations" a
JOIN "AuthorizationHolds" h ON h."Id" = a."HoldId"
WHERE h."Status" IN (1, 3);
```

Do not remove the BIN from `OwnBins` or its rule to "bring purchases back": without them they could be approved without checking the card.
