# Proposal: Re-encrypt notification destinations after a key rotation

## Why

Notification emails and phone numbers are encrypted with the active vault key, but re-encryption only migrates cards. After a rotation they stay under the old key:

- When the old key is retired, pending notifications cannot be decrypted and end in `DeadLetter`.
- The check before retiring a key does not count them, and its SQL uses table and column names that do not exist.

## Scope

- Include notification destinations in the existing re-encryption batch, endpoint and scheduled job.
- Correct the retirement check and the other SQL and field names in both rotation runbooks.

## Out of scope

- Deleting destinations that are no longer needed.
- Blocking the retirement of a key in software. It stays a manual check.
