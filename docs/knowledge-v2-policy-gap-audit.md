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

The latest fully validated code head is
`567422201cf78f0b6244fff5cabf49a6740ce50b`. The standalone workflows and
the aggregate PR CI all completed successfully on 2026-12-31:

- API Control Plane CI `52955777314`: success. Fast Gate reported 3,120
  passed and 84 skipped; Windows Static Gate, Full Gate / Build Package,
  control-plane tests, Knowledge V2 bridge integration regressions and Ubuntu
  container/OCR smoke tests passed.
- Windows x64 release build `52955777463`: success. Bot x64 compilation,
  ShopKey DPAPI isolation, Knowledge V2 feedback, strict SQLite, database
  recovery, concurrency, auto-delivery crash/restart, visual image lifecycle,
  WPF Knowledge Center operation acceptance, compiled fact/scope regressions,
  persisted SQLite/crash recovery, complete package assembly and package
  verification passed.
- GPTAuto Observer `52955777354`: success.
- Aggregate PR CI `52955777352`: success, including its reusable Windows Bot
  and API workflow jobs.

The compiled offline export self-recall script now has a Windows CI smoke test
using only 128 generated synthetic records and 256 title/alias queries. The
latest run reported 256/256 references in recall, Top-1/Top-5/Top-10 all
256, and MRR 1.0. This validates the script and compiled engine invocation
path; it is not a replay of the retained 874 real knowledge records and is
not a semantic paraphrase benchmark.

The persisted SQLite stress gate passed with 50,001 records, a 181.3-second
recall soak, 19,000 recalls, p95 0.26 ms, and a 0.43 MB managed heap delta.
The four-shop isolated startup stress passed with 20,004 records, peak
aggregate working set about 961 MB and peak aggregate private bytes about
914 MB.

The complete x64 package is Actions artifact `18326886617`
(13,047,895 bytes). The downloaded archive SHA-256 is
`4f168dc5da49a49bd21c5a549827e0d8292efc9b056d659e6f39872b3331a83c`.
The archive contains `Bin/Bot.exe` and `data/README-PARAMS.txt`, and does
not contain `params.db`. This is a CI-verified package artifact, not a formal
release and not live 千牛-device acceptance.

### Retained export follow-up

A fresh aggregate-only inspection of the retained export
`qianniu-knowledge-center-v2-20261229-155857.json` (exported 2026-12-29)
confirmed 874 total records, 862 enabled/active and 12 inactive. The active
set has 6,148 aliases, 1,978 normalized title/alias keys, 428 shared-key
groups, 421 groups with distinct normalized answers, and 809 records in those
conflicting groups. Eight keys exceed the 96-candidate recall budget; the
largest posting group contains 397 records. The active set has 751 normal and
111 high-risk records; only one active record has a ProductId, and no active
record has Conditions, RequiredContext, image evidence or order evidence.
These are aggregate collision signals, not instructions to disable records.

The source metadata contains known localized values (including 历史聊天扫描,
智能导入, 视觉AI and 人工修改). The audit script now has an explicit
allowlist for observed localized source labels while continuing to bucket
unknown metadata without echoing it. A regression covers localized labels and
privacy-safe aggregation.

The compiled offline export self-recall script is available and its synthetic
CI smoke now passes, but it has not yet been run against the retained 874-record
export with a Windows runtime in a private environment. Self-recall metrics
would still be diagnostics, not a substitute for an independently labeled
semantic paraphrase set. The live seller-catalog category fixture, two-live-
device cloud sync/conflict recovery, and real buyer-message recall-to-send-to-
echo acceptance remain unverified. The connected SentinelX/Termix hosts expose
only Ubuntu; no live Windows 千牛 test device is currently reachable.

### Remaining release gates

1. Run the compiled offline self-recall audit against the retained 874-record
   export in a private Windows environment and record Recall@K, ranking and
   applicability aggregates without uploading record-level content.
2. Build an independently authored and labeled buyer-question paraphrase set;
   measure correct direct-reply, false-hit and false-block rates.
3. Capture real seller-catalog response fixtures and validate explicit numeric
   category IDs, product/category mapping and same-ShopId isolation.
4. Finish auditing conditional-advice and pre-send alternate candidate paths;
   diagnostic/manual-only candidates must never become answer authority.
5. Add safe bulk editing across shop/product/category strategy rules.
6. Prove cross-device strategy revision sync, durable audit reconciliation,
   concurrent revision/CAS writes, rollback and old-client/unknown-version
   migration with two live Windows devices.
7. Add privacy-safe decision telemetry for retrieval, ranking, policy
   rejection and conflict rejection.
8. Complete real Windows/千牛 acceptance with redacted evidence.

PR #867 remains Draft and Issue #864 remains open. Do not merge, publish, or
close until the remaining release gates have evidence.


## Live cloud tenant audit (2027-01-01, aggregate-only)

A read-only audit was run directly against the connected production API-control-plane
SQLite database using `mode=ro&immutable=1`. No record-level content or identifiers
were exported, and no database rows were modified.

- The current primary tenant state is revision 24, updated at
  `2026-12-31T02:57:05Z`; the stored JSON SHA-256 matches the persisted digest.
- The live cloud state contains **876 records: 864 enabled/active and 12 inactive**.
  This is newer than the retained 2026-12-29 export previously audited (874 total,
  862 active); use revision 24 as the current corpus for subsequent offline tests.
- The active corpus has 6,150 aliases (7.118 per active record); 86 records have
  more than 10 aliases. All 864 active records have non-empty titles and answers.
- Risk labels: 753 normal and 111 high. Only one active record is product-bound;
  no active record has populated conditions, exclusions, required context, image
  evidence or order evidence.
- The live collision audit reports 1,980 normalized title/alias keys, 428 shared
  keys, 421 keys with distinct normalized answers, 809 records participating in
  conflict groups, 291 cross-intent groups, 288 cross-predicate groups, 372
  cross-subject groups, 126 groups containing high-risk records, and 8 keys over
  the 96-candidate budget (largest posting group: 397). These are review signals,
  not automatic disable/delete instructions.
- Cloud sync has 2 registered devices, 1,445 revision-history rows, 1,429 origin
  rows and 439 feedback events. Both devices have verified revision and feedback
  receipts. One device's last-seen timestamp is 2026-12-22; the other was active
  on 2027-01-01. This is evidence of server-side receipt verification, but not
  proof of simultaneous two-device Windows UI acceptance or conflict recovery.
- The production DB does not yet contain the strategy-history/receipt tables
  introduced by PR #867, and the current runtime log has no strategy-sync endpoint
  activity. This is expected while PR #867 remains unmerged; strategy cloud sync
  must be verified after deployment.
- The live runtime log's latest 5,000-line window contains no 5xx responses in the
  scanned request summary except one generic OperationalError line; 403s are
  present and need separate endpoint-level investigation before they can be
  classified as unrelated or benign.

The new `scripts/audit_knowledge_v2_tenant_state.py` performs this aggregate-only
audit locally against a SQLite tenant database in immutable read-only mode. It
never emits record text, record IDs, device IDs, shop keys or client identifiers.
Its unit tests verify privacy-safe output, collision metrics and non-mutation.


## Record and bulk policy editor inheritance correction (2027-01-01)

A UI review found that the record policy editor converted an unset (inherit) value
into explicit booleans whenever the user opened the bulk policy editor and saved
the batch. For example, an unchecked semantic/context gate was serialized as
`true`, which could override a restrictive shop-level strategy even though the
product requirement says unconfigured record policies must inherit their parent.

The editor now uses three states consistently:
- Indeterminate (horizontal dash): inherit shop/product/category strategy; serialize
  as `null`.
- Checked: explicitly enable the restriction (for example, manual review required,
  exact-only matching, no context inheritance, or required product/order/image evidence).
- Unchecked: explicitly disable that restriction / allow the corresponding capability.
- The manual-review control writes both paired fields consistently; returning to
  indeterminate clears both overrides.
- The indeterminate event is tracked as an edit, so changing back to inheritance
  is not silently discarded.
- Both single-record and bulk editor help text now explain the inheritance behavior.

The regression test
`tests/test_knowledge_v2_record_policy_editor_inheritance_static.py` verifies
that loading null preserves the indeterminate state and that saving null does not
write explicit permissive booleans. This closes the record-level override path
that could otherwise defeat shop-level policy inheritance.
