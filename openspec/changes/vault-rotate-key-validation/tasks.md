# Tasks

- [x] 1. Validate the key before changing state and answer 400.
- [x] 2. Run the CardVault unit and PostgreSQL suites and record the evidence.

## Evidence

- RED: 3 of 3 new tests failed on assertions. The endpoint answered 500 and `k-missing` was stored as the active key.
- GREEN: CardVault unit suite 887/887; PostgreSQL integration suite 27/27 (it does not cover rotation, because it does not reference the API project).
- An independent read-only review found no blockers.
