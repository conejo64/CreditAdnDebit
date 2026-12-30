# Linked reversal audit
Branch codex/t1-reversal-audit; ask-on-risk (~230 lines); PostgreSQL 16, local T1 builds authorized.
## Specs
S1. "Ejecutá solo T1." "si fiera autorizado" — require Idempotency-Key for linked reversals and migrate audit identity.
S2. "demostrar en PostgreSQL que ambas respuestas conservan registros distintos, vinculados a la operación original, sin duplicar evidencia al reprocesar ni romper la lectura histórica."
S3. "dale fiera autorizado" (L5) overrides the original build restriction for local T1 compilation and verification only.
## Tasks
- [x] T1 S1–S3 inline (one coupled change, independent verification for migration/API/concurrency); baseline RED 23505, GREEN 8/8 integration, HTTP proof passed.
## Log
L1. Dale fiera, continuemos con T1 para separar la auditoría de autorización y reverso.
L2. si fiera autorizado
L3. Baseline 930c12c; Engram mirror unavailable. No T2 dispatch or outcome changes.
L4. Direct SQL passed on isolated PostgreSQL 16, both fresh and historical baseline tables; rollback refused keyed data. Static review identified EnsureCreated bypass on existing Development databases; use the existing PostgreSQL migration path. Fresh .NET/API and simulator checks remain pending; no build, commit or deployment. RDD disabled globally.
L5. 2026-12-17: dale fiera autorizado
L6. Initial fresh tests: 166 unit passes; 7/8 integration. Shared adopter refuses chains longer than the baseline by design. Exercise manual adoption only on known current disposable schema.
L7. 2026-12-18: dale fiera pero ya terminemos T1 estamos en esto desde hace algun tiempo necesito que terminiemos eso
L8. Verified 166 unit tests, 8/8 PostgreSQL 16 integrations (also repeated independently), synthetic .NET TestServer with actual routes, handler and audit persistence, and Angular development build plus offline simulator retry check. No deployment. RDD disabled globally. Engram mirror pending.
L9. POST /api/iso/reversal requires Idempotency-Key (nonzero UUID in D format). Reuse it on retries; use a new UUID for a distinct logical reversal. Invalid keys: 400. Conflicting evidence: 409, original preserved. No guarantee of single concurrent dispatch (T2).
L10. PostgreSQL Development now migrates. Inspect unversioned schemas against a verified baseline before startup; adoption requires manual reconciliation, not blind stamping. Apply 20261216000100_LinkedReversalAudit before new writers. After keyed writes retain schema and roll forward.
