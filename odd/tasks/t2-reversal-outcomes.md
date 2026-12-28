# Linked debit reversal outcomes
Branch codex/t2-reversal-outcomes from 1758cbd; ask-on-risk (~360 lines); .NET 9, isolated PostgreSQL 16.
## Specs
S1. "Record truthful reversal outcomes and prevent duplicate dispatch (F2)." D2: acceptance, rejection, unknown, replay and concurrent callers; preserve API fields.
S2. "autorizado para implementar, compilar y hacer todas las pruebas necesarias en ambientes aislados."
## Tasks
- [x] T2 S1-S2 inline, one coupled unit. Risk 1/3/4; independent verification passed.
## Log
L1. Dale fiera, arranquemos T2, autorizado para implementar, compilar y hacer todas las pruebas necesarias en ambientes aislados.
L2. Engram unavailable. No real network, deployment, T3, advice or capture changes.
L3. RED: competing requests dispatched twice; missing response threw; timeout escaped. GREEN: 166/166 unit and 15/15 isolated PostgreSQL 16 integration tests, including seven forced competing-insert scenarios. Angular development build and offline status/retry probes passed. Independent recheck passed after adding the barrier.
L4. Linked 0400 only. Persist the claim before dispatch, outside network I/O. SIMULATOR 0410/00 confirms, 0410/05 is the decline fixture. Other outcomes require reconciliation, not blind retries. No real network decision table, ledger guarantee or crash injection. Retain schema after writes. No deployment. RDD off.
L5. Offline restore aligned Kafka 2.6.0. TLS startup test failed once, then passed alone and with the full suite. Engram personal continuity note saved; workspace mirror unavailable.
