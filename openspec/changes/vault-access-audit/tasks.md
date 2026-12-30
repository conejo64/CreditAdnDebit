# Tasks

- [x] 1. Store vault operations in the audit log, in the same transaction.
- [x] 2. Filter the audit query by event type prefix.
- [x] 3. Show the events in the Vault screen and tell failure apart from empty.
- [x] 4. Run the unit, PostgreSQL and frontend suites and record the evidence.

## Evidence

- RED: 6 of 12 selected backend tests failed on assertions; one showed that detokenize returned the PAN when the audit row could not be stored. The new screen tests failed on `eventName` being undefined and on the missing prefix.
- An independent read-only review found one blocker: a request id over 64 characters made the audited save fail. RED on PostgreSQL (`22001`), then fixed.
- GREEN: CardVault unit suite 884/884, PostgreSQL integration suite 27/27, frontend 138/138, production build passes.
- Local run: tokenize and detokenize of a test card answered 200 and stored both events, and the Vault screen lists them.
- Not verified on PostgreSQL by an automated test: the vault operations themselves (`TokenVaultService` lives in the API project, which the integration project does not reference).
