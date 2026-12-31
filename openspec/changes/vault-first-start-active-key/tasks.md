# Tasks

- [x] 1. Store the configured active key on the first start.
- [x] 2. Correct the rollback step and document recovery in the runbook.
- [x] 3. Run the CardVault unit and PostgreSQL suites and record the evidence.

## Evidence

- RED: 4 of 5 new cases failed. Startup answered `Unknown KeyId: k1`, or stored `k1` although `k3` was configured. The fifth pins that a stored key wins, which already held. A legacy `PrimaryKeyId` case was added after the fix.
- GREEN: CardVault unit suite 893/893.
- PostgreSQL integration suite: the first run had one failure while opening a database connection (26/27); the unchanged rerun passed 27/27. It does not cover the vault startup.
- Real service on a temporary empty PostgreSQL database with only `k3`: it started and stored `k3`. With `k1` stored by hand it failed with `Unknown KeyId: k1`, and started again after the runbook recovery.
- An independent read-only review found no code blockers. Its finding on the recovery steps (notification destinations are also encrypted with vault keys) is covered in runbook section 9.
