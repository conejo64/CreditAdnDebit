# Tasks

- [x] 1. Migrate notification destinations in the re-encryption batch.
- [x] 2. Correct both rotation runbooks and run their SQL against a real database.
- [x] 3. Run the CardVault unit and PostgreSQL suites and record the evidence.

## Evidence

- RED: 6 of 6 new cases failed on assertions, because destinations were not migrated.
- An independent read-only review found no blockers. It described the rollback race; its two cases failed with `AuthenticationTagMismatchException` without the fix and pass with it. Smaller findings on paging, tests and runbook wording were also applied.
- GREEN: CardVault unit suite 901/901.
- PostgreSQL integration suite 27/27, before the review corrections. It does not cover re-encryption.
- Real service on a temporary PostgreSQL database, final code: the scheduled job migrated two destinations, which then decrypted with the new key alone, and skipped and logged a corrupt one. The runbook check reported it, and the corrected check and re-encryption audit queries ran as written.
