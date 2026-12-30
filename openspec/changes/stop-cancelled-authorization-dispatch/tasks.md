# Tasks

- [x] Add a regression test for cancellation during outbound event publication.
- [x] Check cancellation before connector dispatch after event publication.
- [x] Run the focused regression and the existing authorization unit tests.
- [x] Verify the change with PostgreSQL and the real publisher during Kafka failure; confirm persisted audit evidence and connector call count.

## Evidence

- The regression failed before the guard: the connector was called once after cancellation.
- With the guard, the focused regression passed (1/1) and authorization unit tests passed (6/6), using isolated build outputs.
- An isolated PostgreSQL probe using the real publisher and an unavailable localhost Kafka endpoint cancelled after five seconds. It returned `OperationCanceledException`; the transaction remained `PENDING`, with one `OUT` audit row, no `IN` row, and zero connector calls. PostgreSQL was a disposable container; no existing transaction was replayed.
- This verifies cancellation observable at the checkpoint, not recovery, redelivery, concurrent retries, Kafka delivery after cancellation, or cancellation racing with connector invocation. The running demo has not been restarted with the change.
