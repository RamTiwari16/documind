# ADR-012: Chat audit records metadata, not text

- Status: Accepted
- Date: 2026-11-13
- Milestone: M3

## Context

Spec component 19 wants every question, answer, source, model, template version, token count, latency and guardrail flag audited
"with PII masked", and an audit retention setting. PII masking (Presidio, with Aadhaar and PAN recognisers) is milestone M5. Until then
nothing can promise that a question or an answer is free of personal data, and the audit log is readable by every Admin for as long
as it is kept (M1 and M2 already keep file names and e-mail addresses out of audit details for the same reason).

## Decision

1. **`AuditLogs` gains the spec 4.6 columns** `Intent`, `Model`, `TemplateVersion`, `SourcesJson`, `TokensIn`, `TokensOut`,
   `LatencyMs`, `GuardrailFlags` (all nullable, so the M1 and M2 rows are unchanged). `ToolCallsJson` comes with the tools in M6.
2. **Chat audit rows hold ids, counts, flags and timings only**: the cited document ids, token counts, the model and template
   version, latency, the guardrail flags and the outcome. The question and the answer stay in `ChatMessages`, which only the chat's
   owner can read. The full, masked text in audit is added with PII masking in M5. *(Revised by ADR-018, M5: the audit stays text-free, because the masker finds only four kinds of data; PII reaches the audit only as flags.)*
3. **Events audited** (`AuditActions`): an answered turn, a turn answered with the fixed "not found" message, a refused or blocked
   answer, `permission_leak_blocked`, an upstream failure, and an aborted turn.
4. **Retention** is `Audit:RetentionDays` (default 0 = keep for ever, never negative). A purge in the existing background-job host
   deletes only audit rows older than the setting.
5. The Admin audit list returns the new fields; its filters are unchanged.

## Consequences

- An Admin can see who asked something, when, which documents were used and what the guardrails did, but not what was asked or answered.
- Investigating a specific answer needs the chat owner's `ChatMessages` row, by design.
- Deleting a chat deletes its messages but not its audit rows (the audit rows hold no text).

## Alternatives considered

- **Store the masked question and answer now**: needs the M5 PII work first; a regex stop-gap would give false assurance.
- **Store the raw text and restrict who reads audit**: breaks the "no PII in audit" rule of spec section 7.
- **A separate chat-audit table**: more tables for the same reader; the Admin page would need to merge two sources.
