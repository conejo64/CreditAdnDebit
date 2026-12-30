# Tasks

- [x] 1. Keep the reset token out of logs.
- [x] 2. Revoke refresh tokens on administrative block and password reset.
- [x] 3. Reject refresh while the user is locked out.
- [x] 4. Make concurrent rotation, revocation and logout safe.
- [x] 5. Run the CardVault unit suite and record the evidence.

## Evidence

- RED on 930c12c: 4 of 6 new cases failed on assertions (token present in the log, 2 sessions still active after block and after reset, refresh answering 200 while locked out). The other 2 are controls for unchanged behaviour.
- GREEN: full CardVault unit suite 871/871, EF InMemory. An independent read-only verification found no blockers.
- Concurrency RED: 4 of 4 race tests failed, then 2 more for the gaps found on SQL Server. GREEN: full CardVault unit suite 877/877.
- SQL Server 2022 (disposable container, schema created by the migrations, real handlers in parallel, no committed test): no live session left and no errors. Default locking reads: 31 refresh/refresh, 883 refresh/revoke-all, 97 refresh/logout. Read committed snapshot: 25, 43 and 66.
- Not verified: the complete HTTP flow against SQL Server. The SQL Server races are not part of CI.
