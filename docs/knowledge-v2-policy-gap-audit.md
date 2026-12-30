# Knowledge V2 policy gap audit (2026-12-30)

This note records verified implementation boundaries on PR #865 at
`78aa6b9190bd3a0cf000daa6a97e72265c2b821f`. It is an implementation checklist,
not a claim that the remaining policy work or real-client acceptance is complete.

## Verified in the current branch

- `KnowledgeV2RecordPolicy` uses nullable flags so an unset business restriction
  is distinguishable from an explicit restriction.
- `AllowsAutomaticUse` enforces explicit manual-review, auto-direct-reply,
  order, image, context-inheritance, semantic-match, product-match and
  conditions flags.
- A damaged or unsupported persisted policy fails closed.
- `IsApplicableForConflict` intentionally bypasses automatic-use permission
  while retaining the shared applicability core. This lets manual-only or
  no-auto-direct-reply knowledge remain visible as contradiction evidence.
- The semantic parser contains built-in query-intent and context classification
  patterns. These are parsing/ranking heuristics, not by themselves proof that
  a record has an explicitly configured product/order/image restriction.
- The policy model currently declares strategy-scope/target and conflict-action
  fields, but validation in `IsValid` only accepts the `shop_default` scope,
  requires an empty target and empty conflict action, and rejects unknown
  extension fields. Therefore the full inheritance hierarchy is not yet
  implemented and must not be represented as available.

## Remaining implementation gates

1. Define a versioned strategy document separate from per-record policy:
   shop default, category, product and record override; validate target
   ownership and ShopId on every read/write.
2. Implement deterministic resolution order:
   record > product > category > shop > general default. Persist the resolved
   strategy revision/source in each decision for reproducibility.
3. Keep identity isolation and physical send validation outside configurable
   policy. A strategy must never override ShopId, buyer/session identity,
   authorization or send-safety checks.
4. Audit every business applicability gate in the candidate and conflict
   paths. Distinguish explicit record constraints from legacy descriptive
   fields; do not reinterpret empty legacy fields as requirements.
5. Add migration and round-trip tests for old clients, unknown versions,
   concurrent revision/CAS writes, rollback and per-ShopId isolation.
6. Add decision telemetry for retrieval, ranking, policy rejection and
   conflict rejection without logging buyer message/answer contents.
7. Replay the retained knowledge corpus locally and report Recall@K,
   Top-1 accuracy, correct direct-reply rate, false-hit and false-block rates.
   Do not upload record-level customer content.
8. Complete Windows/千牛 real-client acceptance with redacted evidence before
   marking PR #865 ready for review.

## Acceptance status

The CI runs reported for the preceding head are not a substitute for a replay
of the current 874-record corpus or Windows/千牛 real-client acceptance.
PR #865 remains draft until those gates have evidence. No release or merge is
authorized by this audit note.
