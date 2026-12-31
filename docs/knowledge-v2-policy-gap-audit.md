# Knowledge V2 policy gap audit (2026-12-30)

This note records verified implementation boundaries on successor PR #867 at
`dabfe6f2db1aea6e972723a8f48fbff5bce6471e`. It is an implementation checklist,
not a claim that the remaining policy work or real-client acceptance is complete.

## Verified in the current branch

- `KnowledgeV2RecordPolicy` uses nullable flags so an unset business restriction
  is distinguishable from an explicit restriction.
- `AllowsAutomaticUse` enforces explicit manual-review, auto-direct-reply,
  order, image, context-inheritance, semantic-match, product-match and
  conditions flags, using the merged strategy snapshot rather than record-only policy.
- The decision query loads one immutable strategy snapshot under the resolved
  ShopId before recall. Load failures are fail-closed.
- Product and `category:` entity identifiers from the query and record are
  passed to the resolver; strategy policy now gates automatic applicability
  before candidate ranking and score/confidence floors are applied during ranking.
- The final direct-reply decision also applies the resolved strategy and
  records its source scope/revision.
- A damaged or unsupported persisted policy fails closed.
- AI-context and contextual-evidence eligibility now call `AllowsAutomaticUse`
  against the merged strategy snapshot, so manual-only, no-auto-reply, product,
  order, image, context and score restrictions cannot be bypassed by these
  alternate context paths.
- `IsApplicableForConflict` intentionally bypasses automatic-use permission
  while retaining the shared applicability core. This lets manual-only or
  no-auto-direct-reply knowledge remain visible as contradiction evidence.
- The semantic parser contains built-in query-intent and context classification
  patterns. These are parsing/ranking heuristics, not by themselves proof that
  a record has an explicitly configured product/order/image restriction.
- Category IDs are now parsed only from explicit numeric seller-catalog fields
  (`categoryId`, `category_id`, `leafCategoryId`, `leaf_category_id`, `catId`,
  `cat_id`). Product-to-category lookup is bound to the runtime stable ShopId,
  reads the raw complete `mtop.tmall.sell.pc.manage.async` catalog snapshot (not
  local/manual UI overlays or partial recommendation fallback), and rejects
  missing or ambiguous mappings when category rules are enabled. The lookup
  index is cached against the raw catalog file modification time. This path is
  implemented but still needs a captured real 千牛 response fixture containing
  category fields and Windows runtime acceptance.
- A first shop-level strategy editor is available from the Knowledge V2
  records toolbar. It edits one shop-default, product or category rule at a
  time; supports tri-state inheritance for semantic matching, context,
  auto-reply and manual-review flags; accepts optional score floors; requires
  an operator reference; and saves with revision CAS. The management loader now includes disabled tombstones, and the editor can
  browse, disable and re-enable existing rules with revision-CAS writes. The
  editor also distinguishes an explicit “new strategy” selection from editing
  an existing shop-default rule, preventing accidental reuse of its revision. It
  still edits one rule at a time and does not yet provide history/rollback or
  a bulk strategy editor.
- The compiled Windows fact/scope regression fixture now supplies an explicit ShopId and empty loaded strategy snapshot for legacy semantic-only cases. Production code intentionally fails closed when that snapshot is absent; tests no longer rely on an implicit unscoped default.
- Standalone FAQ re-evaluation after an unresolved working-memory expansion now carries forward the exact ShopId-scoped strategy snapshot from the original decision. It deliberately drops inherited context but does not lose policy authority; missing snapshots still fail closed.
- The read-only export self-recall audit now initializes the same immutable ShopId policy snapshot required by production recall/applicability. Its empty per-shop rule set exercises inherited defaults rather than accidentally testing the missing-snapshot fail-closed path.
- Cross-device cloud sync and end-to-end revision audit remain incomplete.

## 874-record export aggregate audit (read-only; 2026-12-31)

The retained private export was materialized locally for aggregate-only inspection.
No title, alias, answer, record ID or customer content was copied into this
repository or GitHub comments.

- 874 total records; 862 enabled/active and 12 inactive.
- The active set contains 6,148 aliases (7.13 per active record); all 862 have
  at least one alias. 86 records have more than 10 aliases.
- Active record types: 583 business facts, 181 procedures, 40 safety rules,
  39 presale entries, 17 order rules, one after-sale entry and one learning
  candidate. Risk labels: 751 normal and 111 high. All 862 active records have
  non-empty titles and answers.
- The active set contains 6,148 aliases (7.13 per active record); all 862 have
  at least one alias. 86 records have more than 10 aliases.
- 861/862 active records have no ProductIds (one has a product binding); no
  active record has populated Conditions, Exclusions, RequiredContext, image
  evidence or order evidence. This is consistent with the intended
  default-general migration.
- There is one normalized title-key collision with different answers. Of
  1,976 normalized alias keys, 428 are shared by multiple records and 421 are
  shared across records with distinct normalized answers; 809 active records
  participate in at least one such ambiguous alias group. 291 groups cross
  intent, 288 cross predicate and 385 cross subject. 126 ambiguous groups
  include at least one high-risk record (19 contain only high-risk records).
  These are collision candidates, not proven business contradictions; the
  production conflict/applicability engine must distinguish them using intent,
  predicate, subject and scope.
- The aggregate audit strengthens the next retrieval gate: generic topic
  aliases must not independently trigger the exact-question score boost or
  bypass the candidate-margin check. The scorer now caps alias similarity at
  0.90 for non-interrogative buyer turns while retaining full exact weight for
  explicit question forms such as “多少钱” and “怎么绑定”. The Windows
  reflection regression covers both paths.

The read-only compiled export audit script now re-scores each recalled candidate
with the production `Score` method and reports deterministic title/alias-to-source
self-retrieval Top-1/Top-5/Top-10 and MRR, alongside recall/applicability counts.
These are self-retrieval diagnostics only: each query is generated from the same
record's own title or alias. They do not measure semantic paraphrase recall,
production false-hit/false-block rates, or correct direct-reply accuracy. A
separately curated, independently labeled buyer-question set is still required
for those release gates. The script emits aggregate counts only.

## Remaining implementation gates

1. Capture and test real seller-catalog response fixtures to verify which
   explicit category-ID fields are actually returned; then validate product to
   category mapping against live 千牛 data and same-ShopId isolation.
2. Audit any remaining conditional-advice and pre-send paths for alternate
   candidate entry points. Conflict detection intentionally retains applicable
   manual-only evidence; ensure it cannot be used as answer/context authority.
3. Add safe bulk editing across multiple shop/product/category strategy rules.
4. Complete cross-device cloud sync for strategy revisions and durable audit
   reconciliation; local SQLite history/rollback is implemented but has not
   yet been proven against two live Windows devices.
5. Add migration and round-trip tests for old clients, unknown versions,
   concurrent revision/CAS writes, rollback and per-ShopId isolation.
6. Add decision telemetry for retrieval, ranking, policy rejection and
   conflict rejection without logging buyer message/answer contents.
7. Replay the retained 874-record knowledge corpus locally and report Recall@K,
   Top-1 accuracy, correct direct-reply rate, false-hit and false-block rates.
   Do not upload record-level customer content.
8. Complete Windows/千牛 real-client acceptance with redacted evidence before
   marking PR #867 ready for review.

## Acceptance status

Latest fully validated code head `dc912f5cf4653694d61804974aee0c14a9ca4ccb` passed all three workflows on 2026-12-31. Follow-up policy hardening is now on head `7d7fd56c0b2ae476039111d14f58f5fb2c0bd666` and must pass a fresh, non-cancelled workflow set before it is treated as validated:

- Windows x64 release build `52923878474`: success. The compiled Knowledge V2 fact/scope regressions passed, as did the WPF Knowledge Center operation acceptance, persisted SQLite/crash-recovery regressions, concurrency, updater/lifecycle checks, complete package assembly and package verification. The complete x64 package artifact was produced (SHA-256 digest `f64c94b63c34beb6ed9a580f20ba97863b9773b86a828c10d4a9a87ffd808fa4`).
- API Control Plane CI `52923878470`: success. Fast Gate, Windows Static Gate, Full Gate / Build Package, Knowledge V2 bridge integration regressions and Ubuntu container startup/OCR smoke tests passed.
- GPTAuto Observer `52923878480`: success.

This is a clean CI/build result for the current PR head, not a formal release and not live-device acceptance. The PR remains Draft and no release tag has been created from this head.

The dedicated buyer-message “add direct answer” flow routes incomplete/context-dependent questions from the short dialog into the full Knowledge V2 record editor, pre-populating the buyer question and operator answer. The dedicated path requires a business subject or at least one explicit applicability condition, required context or bound product ID before saving. It re-checks the final edited question and answer for high-risk content at save time. Static regressions cover the handoff, preservation of question/answer/shop scope and the final save-time risk check.

The compiled offline export self-recall script is available, but its self-recall metrics are not a substitute for an independently labeled semantic paraphrase set. The retained 874-record export has aggregate collision/scope statistics recorded above; a fresh full compiled recall replay and independent buyer-question set have not been run in this acceptance cycle. The currently connected SentinelX host is an Ubuntu tunnel host, and the Termix host list exposes only the Ubuntu MCP host; no live Windows 千牛 test device is currently reachable through these connections. Consequently, live seller-catalog category fixtures, two-live-device cloud sync/conflict recovery, and real buyer-message recall-to-send-to-echo acceptance remain unverified.

The follow-up hardening adds the missing `AllowsAutomaticUse` check to `IsEligibleAiContextMatch`, preventing AI-context candidates from bypassing explicit record/shop policy. A targeted static regression was added. Its Actions attempts were cancelled while the branch head was being updated; the latest head still needs a fresh completed CI result.

The next review found a second authority-boundary issue in `RequiresEvidenceGate`: a non-null `SelectedMatch` was trusted without verifying that it was an approved, eligible production match. Since the visible match list may include diagnostic candidates, an ineligible selected candidate could suppress a typed evidence gate. The helper now validates `SelectedMatch` through the same production eligibility check and falls back only to approved, eligible matches. A targeted static regression covers this path. Commits: `1ead25063a8ec94daccbbd80405216b0491dd6bf` (fix), `ee82749de60f3800bfc1207f65c68d18f88b53b8` (test). The new head needs fresh CI before this follow-up is treated as validated.

PR #867 remains Draft; Issue #864 remains open. Do not merge, publish, or close until the remaining gates above have evidence.