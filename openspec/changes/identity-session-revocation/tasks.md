# Tasks

- [x] 1. Keep the reset token out of logs.
- [x] 2. Revoke refresh tokens on administrative block and password reset.
- [x] 3. Reject refresh while the user is locked out.
- [x] 4. Run the CardVault unit suite and record the evidence.

## Evidence

- RED on 930c12c: 4 of 6 new cases failed on assertions (token present in the log, 2 sessions still active after block and after reset, refresh answering 200 while locked out). The other 2 are controls for unchanged behaviour.
- GREEN: full CardVault unit suite 871/871, EF InMemory. An independent read-only verification found no blockers.
- Not verified: behaviour on SQL Server, and the in-flight race described in the design (read from code, not reproduced).
