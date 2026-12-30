# Design: Reversible debit transactions with durable evidence

Read only the section linked from the active task. [Proposal](proposal.md) defines scope; the spec deltas define behavior; [tasks](tasks.md) defines verification and handoff.

## D1 — Reversal audit identity

Preserve the original trace as the correlation key. Give each logical operation (authorization or reversal) a stable internal identity and distinguish inbound and outbound messages within that operation. A linked reversal must not overwrite or compete for the authorization's audit slot. An exact audit replay is idempotent; a different operation is never treated as a replay just because its direction is the same.

Linked reversal clients must supply a nonempty UUID in Idempotency-Key, stable across retries and fresh per logical reversal. Scope it by original trace and direction. A null ReversalId retains the original authorization/legacy slot. Only masked evidence is compared; a conflicting replay fails without replacing the first response. The key identifies evidence, not a dispatch lock (T2). Upgrade the schema before switching writers; drain old writers. Once keyed rows exist, retain the schema and roll forward; downgrade must refuse evidence loss.

Prefer an additive schema migration: introduce operation identity for new audit rows, keep existing rows and reads compatible, and replace the two-column uniqueness rule only after its successor protects both legacy and new rows. A legacy row may derive its operation identity from the original trace or remain protected by a legacy-only constraint. Verify the chosen rule against PostgreSQL with fresh and upgraded schemas; check dependent read models and queries for equivalent deduplication assumptions. Preserve the existing lookup shape and its authorization; do not overwrite original rows to fit an old response model. Establish how rollback preserves already-written evidence before allowing new-format writes; do not restore the old unique index blindly once linked messages exist.

**Rejected alternative:** Removing uniqueness alone eliminates the immediate insert error but also removes the replay invariant. Reusing the original audit row hides the original evidence.

## D2 — Reversal state and idempotency

Persist a uniquely claimed logical intent before dispatching to the connector. Reuse an existing identifier or add an internal business key scoped to the original transaction and the existing authorized request boundary. The claim must be enforced in storage, not by a read-then-send check. Do not hold a database transaction or lock across the network call.

| Connector outcome | Local decision |
| --- | --- |
| Explicit acceptance under the connector's applicable response contract | Record the response and safely transition to reversed. |
| Explicit rejection | Record the rejection; preserve the original financial status. Do not emit a successful reversal. |
| Timeout, disconnect, missing or unclassified response, or a crash across the send-to-save boundary | Treat the outcome as unconfirmed; keep the original operation and reversal traceable pending reconciliation. Do not claim success or blindly resend. |
| Duplicate call for the same logical attempt | Return the known outcome or the existing pending/uncertain result; do not dispatch another reversal. |

Reuse existing transition rules where they apply. Verify response-code semantics for the selected connector; do not invent acceptance codes or a new retry protocol. If the existing public contract cannot express pending or rejected outcomes without a shape or compatibility change, stop that task and record the precise decision required. Keep an auditable distinction between delivery attempts, final reversal acceptance, and issuer ledger effects. Recovery from an uncertain network outcome uses existing supported reconciliation; if none exists, surface it as an operator decision, not an automatic payment retry.

T2 implementation: persist attempts by original trace and Idempotency-Key before sending. Only a definitive decline releases the original for another key. A pending row survives a crash and requires operator reconciliation; no automatic retry. Preserve original financial fields until acceptance. The existing result carries REVERSED, DECLINED or IN_DOUBT; an empty response code means absent. Scope definitive classification to the synthetic simulator (0410, 00; 05 is the explicit decline fixture); do not infer partner semantics. No ledger effect is asserted.

## D3 — IsoSwitch durable publication

Persist each covered state/audit event with the local record that requires it, in one IsoSwitch PostgreSQL transaction. Dispatch through an outbox worker after commit. Retain a stable event identity across retries, preserve required ordering by the applicable aggregate/key, and claim work safely across replicas. A publish followed by a crash before marking sent can produce duplicate delivery; the consumer must deduplicate, not rely on exactly-once delivery.

Inventory the selected topics, envelope, key, current consumers and signature/trace rules before editing. Reuse shared Kafka primitives where compatible. Do not publish both directly and through the outbox for the same logical event, silently change a consumer contract, relax signature verification or move audit ownership to CardVault. If a current reader assumes one inbound event per correlation, preserve the lookup behavior while distinguishing operations. Observability must expose backlog, oldest pending age, failures and exhaustion without sensitive values or high-cardinality labels.

## D4 — CardVault exhaustion and re-drive

Keep the current retry budget unless the existing policy already makes it configurable. Exhaustion must be durably distinguishable from ordinary pending work and independently visible to authorized operators with a count, alert and non-sensitive reason. A re-drive must be explicitly authorized and audited, preserve the original event identity and producer data, and not repeat the domain command. Reuse an existing guarded operations surface if available; otherwise propose the narrowest operational procedure before adding a public endpoint. No direct database mutation as the standard re-drive path. Prevent simultaneous workers or operators from claiming the same work.

## D5 — Supported runtime and verification

Upgrade the solution, test projects, `global.json`, SDK/runtime images, and CI SDK consistently; update documentation that pins the old version. Assess EF Core/provider compatibility and ASP.NET Core behavior changes for auth, routing and startup before updating them. Keep this unit independent of business changes and avoid opportunistic upgrades. Consult the [Microsoft support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) and [ASP.NET Core 10 release notes](https://learn.microsoft.com/en-us/aspnet/core/release-notes/aspnetcore-10.0).

All fault scenarios use isolated test infrastructure. Verify behavior across actual PostgreSQL constraints and the Kafka producer/consumer seam; mock the connector's outcomes rather than talking to a payment network. Capture only sanitized result IDs, traces and counters. Record exact verification outcomes by commit and configuration. Repository no-build rules apply; a stale binary or an unexecuted check is not evidence.

## Pilot decision

The initial offer is a time-boxed paid integration-testing and traceability pilot, not production card processing. A payments owner sponsors it, QA/Integrations supplies cases and a baseline, and Security/Operations signs off on environment boundaries and recovery. CardTech may be a commercial channel, but do not assume a signed deal or authorized operator; verify the legal entity and scope separately before any production discussion.

Agree the case list and measure minutes to execute and document the same regression set before and during the pilot. A 30% decrease is an example negotiation target, not a forecast or a technical requirement. The technical evidence pack covers linked traces, rejected and uncertain outcomes, duplicate-safe re-drive and ledger-effect reconciliation where the actual tested workflow supports it. Where the demo uses a simulated issuer or no ledger seam, label the evidence accordingly; do not claim a real ledger reconciliation. Package operator instructions and a documented no-go decision for unmet gates.

Default commercial follow-on, if the pilot proves value: non-exclusive annual institutional licensing; quote integration and support separately. Do not transfer source or offer production capacity, SLAs or regulatory assurances under this change.
