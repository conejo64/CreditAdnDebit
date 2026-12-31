# Vault Key Rotation Runbook

## 1. Purpose

CardVault stores encrypted PANs and notification destinations (email, phone) under AES-256-GCM with key identifiers managed via `Vault:Keys` configuration. Periodic key rotation is required by:
- **PCI-DSS 3.6.4** — cryptographic key management procedures, including key change at defined crypto-periods.
- **SB Resolución JB-2014-3066** (Junta Bancaria Ecuador) — information security controls for payment data environments.

Rotation involves two steps:
1. Change the **active key ID** (new tokens encrypt under the new key; old tokens remain encrypted under the old key until re-encrypted).
2. **Re-encrypt** existing vault entries and notification destinations to the new key in batches.

---

## 2. Preconditions

Before starting:

- [ ] The new key ID (e.g., `k2`) is provisioned in `Vault:Keys` in the deployment environment's configuration.  Keys must be 32 bytes AES-256, base64-encoded.
- [ ] Confirm the current `vault_admin_ops` rate-limit config: `Vault:AdminRateLimit:PermitLimit` / `WindowSeconds`. If the window is tight, apply a pre-rotation override (see Section 3).
- [ ] Confirm the `EfOutboxPublisher` hosted service is running (check `/health` and application logs for outbox relay activity).
- [ ] Confirm Kafka topic `sw.cardvault.audit` is reachable and the consumer group is healthy (or is acceptable to buffer in the outbox during connectivity gaps).

---

## 3. Pre-Rotation Rate-Limit Override

The `vault_admin_ops` rate-limit policy (default prod: 5 req / 300 s) may be too tight for a controlled rotation window where multiple attempts might be needed.

**Override via environment variable (no redeploy required):**

```bash
# Override for current deployment (Docker / Kubernetes)
VAULT__ADMINRATELIMIT__PERMITLIMIT=20
VAULT__ADMINRATELIMIT__WINDOWSECONDS=300
```

ASP.NET Core's configuration reads `VAULT__ADMINRATELIMIT__PERMITLIMIT` as `Vault:AdminRateLimit:PermitLimit` (double-underscore → colon mapping).

**Revert** this override after rotation completes.

---

## 4. Rotation Procedure

### 4.1 Rotate the Active Key

```http
POST /api/vault/rotate-active-key?keyId=k2
Authorization: Bearer <admin-jwt>
```

**Required role / permission:** `Admin` role OR `vault:rotate-keys` permission claim.

**Expected response (`200 OK`):**
```json
{
  "activeKeyId": "k2",
  "rotatedOn": "2026-05-29T15:30:00.000Z",
  "actor": "admin@example.com"
}
```

**On `403 Forbidden`:** The caller lacks `CanRotateVaultKeys`. Obtain an Admin JWT.  
**On `429 Too Many Requests`:** The rate-limit window is exhausted. Wait for the window to reset or apply the override from Section 3.  
**On `400 Bad Request`:** The `keyId` value is not present in `Vault:Keys`. Provision the key first.

### 4.2 Verify the Rotation

```http
GET /health/vault
Authorization: Bearer <admin-jwt>
```

Expected: `activeKeyId` equals the new key ID.

---

## 5. Re-Encryption Procedure

After rotation, cards and notification destinations still encrypted under the previous key must be migrated. Each batch takes cards first and fills the rest of its limit with notification destinations. Re-encryption runs in batches via the `POST /api/vault/reencrypt?take={n}` endpoint. The `VaultReencryptHostedService` also runs this automatically on a schedule (see `VaultJob` config).

### 5.1 Trigger a Manual Batch

```http
POST /api/vault/reencrypt?take=200
Authorization: Bearer <admin-jwt>
```

**Expected response (`200 OK`):**
```json
{
  "activeKeyId": "k2",
  "updatedCount": 142,
  "rotatedOn": "2026-05-29T15:32:00.000Z"
}
```

Repeat until `updatedCount` returns `0` (nothing readable left to migrate).

> **Note:** An empty re-encrypt batch (`updatedCount = 0`) produces **no audit row** by design. The outbox audit row is only emitted when at least one record is actually re-encrypted (`updated > 0`). A `noop` batch is a normal steady-state result — it means nothing readable is left to migrate. Notification destinations that cannot be decrypted are skipped, so `noop` alone does not allow retiring a key: use the check in section 7.

### 5.2 Monitor Progress

```http
GET /health/vault
Authorization: Bearer <audit-jwt>
```

Fields to observe:
- `lastReencryptUpdated` — number of records migrated in the last batch.
- `lastReencryptStatus` — `"completed"` when records were migrated, `"noop"` when no remaining entries.
- `lastReencryptRunOn` — timestamp of the last run.

### 5.3 Verify Outbox Audit Rows

Query the `"OutboxMessages"` table (or the `sw.cardvault.audit` Kafka topic) for re-encryption completion events:

```sql
SELECT "PayloadJson", "OccurredOn"
FROM "OutboxMessages"
WHERE "Topic" = 'sw.cardvault.audit'
  AND "PayloadJson" LIKE '%cardvault.reencrypt.batch%'
ORDER BY "OccurredOn" DESC
LIMIT 10;
```

Confirm:
- `type` = `"cardvault.reencrypt.batch"`
- `recordsAffected` matches expectations.
- No key material, PAN-like strings, or `nonceB64`/`cipherB64` fields in the payload.

---

## 6. Audit Verification

After rotation + re-encryption, verify the audit trail:

### 6.1 Rotation audit row
```sql
SELECT "PayloadJson" FROM "OutboxMessages"
WHERE "Topic" = 'sw.cardvault.audit'
  AND "PayloadJson" LIKE '%cardvault.vault.rotate%'
ORDER BY "OccurredOn" DESC
LIMIT 1;
```

Expected payload fields: `type`, `actor`, `keyId`, `traceId`, `rotatedAt` (UTC). Must NOT contain key bytes or PAN.

### 6.2 Re-encryption audit rows (one per batch)
```sql
SELECT "PayloadJson" FROM "OutboxMessages"
WHERE "Topic" = 'sw.cardvault.audit'
  AND "PayloadJson" LIKE '%cardvault.reencrypt.batch%'
ORDER BY "OccurredOn";
```

Sum of `recordsAffected` across all batches must equal the cards plus the readable notification destinations that were under the old key.

---

## 7. Rollback

If the rotation must be reverted:

1. **Rotate back to the old key** — call `POST /api/vault/rotate-active-key?keyId=k1`. The old key must still be in `Vault:Keys`; if it is not, add it and redeploy first. Changing `Vault:ActiveKeyId` does **not** roll back: it is only read on the first start, and the stored key wins afterwards.
2. **Re-encrypt back** — run `POST /api/vault/reencrypt?take=500` until `updatedCount=0` to migrate entries re-encrypted under the new key back to the old key.
3. **Confirm** via `GET /health/vault` that `activeKeyId` reverts and `lastReencryptStatus=noop`.

> **Important:** Do NOT remove a key from `Vault:Keys` while cards or notification destinations still use it: they become unreadable, and pending notifications end in `DeadLetter`. Restart every instance after rotating, so that none keeps encrypting with the previous key, finish the re-encryption, and check that both counts are zero:
>
> ```sql
> SELECT
>   (SELECT COUNT(*) FROM "TokenVault" WHERE "KeyId" <> '<active-key>') AS cards,
>   (SELECT COUNT(*) FROM "CustomerNotificationDeliveries" WHERE "DestinationKeyId" <> '<active-key>') AS notifications;
> ```
>
> If `notifications` stays above zero with `updatedCount=0`, those destinations cannot be decrypted. The log names the corrupt ones; the others use a key that is no longer configured. Add that key back and re-encrypt. If it no longer exists, record that those notifications cannot be sent before continuing.

---

## 8. Troubleshooting

| Symptom | Cause | Resolution |
|---------|-------|------------|
| `429 Too Many Requests` on rotation | `vault_admin_ops` PermitLimit exhausted | Wait for the window to reset, or apply the env-var override from Section 3. |
| `400 Bad Request` with `Unknown KeyId` on rotation | The key id is mistyped or not in `Vault:Keys` | Nothing changed. Configure the key, redeploy, and rotate again. |
| CardVault does not start: `Unknown KeyId: <id>` | On a new database, `Vault:ActiveKeyId` names a key that is not in `Vault:Keys`, or is not set and defaults to `k1` | Correct the configuration and start again; nothing was stored. |
| CardVault does not start: `Unknown KeyId: <id>`, and the configuration is correct | The key stored in `VaultSettings` is not in `Vault:Keys`. Versions before this fix stored `k1` on the first start, whatever the configuration said | Follow section 9. |
| `403 Forbidden` | Caller does not have `CanRotateVaultKeys` | Re-authenticate with an Admin account or add `vault:rotate-keys` perm claim. |
| Audit row missing after rotation | `EfOutboxPublisher` not running or Kafka unreachable | Check hosted service logs; outbox row is durable — it will be delivered when connectivity is restored. |
| `InvalidOperationException` on startup: "vault_admin_ops is not registered" | `Program.cs` missing the `AddPolicy("vault_admin_ops")` call | Check `Program.cs` rate-limiter registration block; ensure the policy is added. |
| `updatedCount` never reaches 0 | New entries created under the old key after rotation | Confirm `activeKeyId` changed successfully and the `VaultStartupInitializer` applied it at startup. |
| Base64-like string in audit payload | Bug in payload serialization | Check `TokenVaultService.RotateActiveKeyAsync` — only `keyId` (opaque string) should appear, not the key bytes. |

---

## 9. Recovery: the Stored Active Key Is Not Configured

Stop every CardVault instance and count what is encrypted under the stored key:

```sql
SELECT "ActiveKeyId" FROM "VaultSettings";

SELECT
  (SELECT COUNT(*) FROM "TokenVault" WHERE "KeyId" = '<stored-key>') AS cards,
  (SELECT COUNT(*) FROM "CustomerNotificationDeliveries" WHERE "DestinationKeyId" = '<stored-key>') AS notifications;
```

- **Any count above zero:** add that key back to `Vault:Keys` and start again. Without it, that data cannot be read.
- **Both counts at zero:** store a configured key, then start again:

  ```sql
  UPDATE "VaultSettings" SET "ActiveKeyId" = '<configured-key>', "UpdatedOn" = now();
  ```

  This does not go through the audited rotation endpoint. Record who made the change, when, and why.
