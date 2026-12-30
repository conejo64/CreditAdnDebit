# Proposal: Make one debit flow ready for a synthetic pilot

**Status:** Proposed. No implementation or verification has been completed by this change.

## Why

ZitronSystem needs a dependable authorization-to-reversal demonstration before it can be offered as a paid integration-testing and traceability pilot. Static review identified four gaps on the current baseline:

| Finding | Evidence locator | Consequence |
| --- | --- | --- |
| F1. A reversal response can collide with the original audit row | `AuthorizeTransactionCommandHandler.cs` (inbound audit), `ReversalTransactionCommandHandler.cs` (inbound audit after the connector call), `20261006185159_InitialBaseline.cs` (unique `TraceId, Direction`) | The connector can respond before a duplicate audit insert prevents the local state update. |
| F2. A rejected reversal can be recorded as successful | `ReversalTransactionCommandHandler.cs` (response handling and status update) | `REVERSED` is assigned without evaluating whether the connector accepted the reversal. |
| F3. Switch publication has no durable recovery on the reviewed path | `SwitchEventPublisher.cs` (catches publication exceptions and returns) | A transaction can continue without a recoverable pending audit or state event. |
| F4. CardVault stops picking up exhausted outbox rows | `EfOutboxPublisher.cs` (filters out rows at ten attempts) | The row remains in storage; the reviewed publisher path does not surface an actionable exhausted state or controlled re-drive. |

These are static findings, not executed reproductions. Confirm each applicable finding with focused evidence before altering its behavior.

## Scope

- Require an Idempotency-Key UUID from linked reversal clients (including the simulator). One debit authorization and its linked reversal on the existing IsoSwitch transaction API. Preserve authorization policies, routes and response shape except for the intentional correction of false reversal success.
- Durable delivery of audit and state events for that flow, plus visible and recoverable exhaustion in the CardVault publisher. Preserve service and data ownership: IsoSwitch routes and records switch state, CardVault owns issuer data and ledger, and IsoAudit materializes audit asynchronously.
- A separately reviewable backend upgrade to .NET 10 LTS, followed by an isolated synthetic proof of the flow and a pilot decision.
- Pilot framing: one institution, one debit scenario set, 90 days proposed, synthetic data, no live rails, no live cardholder data, and no movement of money.

## Out of scope

Live network/HSM operation or certification, PCI compliance claims, a core or switch replacement, new products or networks, new public operations APIs as a default, a frontend redesign, multi-tenant SaaS, production deployment, price or contract execution, and partner outreach by the implementation model.

## Relationship to existing work

- [Commercial product readiness](../commercial-product-readiness/proposal.md) still owns demo containment, disclosure and commercial profiles. Its pilot gates remain prerequisites; do not duplicate them here or treat pending tasks as complete.
- This change extends [ISO switch processing](../../specs/iso-switch-processing/spec.md), [event integration](../../specs/event-integration-and-observability/spec.md), and [CI and packaging](../../specs/cicd-packaging/spec.md). It does not archive or supersede those specs.

## Decision gates

| Gate | Required evidence |
| --- | --- |
| Internal demonstration | One synthetic authorization-to-reversal trace, including a rejected and an uncertain outcome. No simulated success presented as real. |
| Customer pilot | Verified correctness, recovery, deployment and pilot-containment checks; a named sponsor; a baseline and agreed success metrics. See [design](design.md#pilot-decision). |
| Live operation | Out of scope. Requires a separate decision and independent evidence of network/HSM readiness, regulatory and PCI scope, security assessment, operational recovery, reconciliation, and ownership. Pilot success does not clear this gate. |
