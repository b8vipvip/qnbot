# Canonical Shop Identity Contract

Status: Phase 1 contract; migration and data-plane consolidation remain gated on verified platform identity evidence.

## Non-negotiable rule

A shop has exactly one permanent business identity: **Shop ID**.

- Windows client: `ShopContext.ShopId`.
- Control Plane: `shop_id`.
- Existing `ShopKey` / `shop_key` / `shop_identity_key` fields and `X-Shop-Key` are legacy compatibility names for the exact same canonical Shop ID. They must never contain or represent a credential.
- The server-issued high-entropy `qns_...` value is the **ShopAccessKey** (店铺授权密钥), an access token only. It authenticates a request for one Shop ID; it is not another shop identity.
- `runtime_client_id` is an internal database surrogate/FK only. It must never be shown to users, sent as a shop identity, or used to choose a shop. Existing client-scoped tables may still use it as a compatibility partition today; the data-plane migration must move authoritative ownership to canonical Shop ID without dropping the internal FK prematurely.
- `CDP SessionId`, WebSocket session, TargetId wrapper, HWND, QN object reference and `shop#...` diagnostic aliases are connection/runtime metadata, not additional shop identities.

## Field-by-field legacy mapping

The spelling `shop_key` is historically overloaded. It is **not safe to infer its meaning from the field name alone**; use the endpoint/table contract:

| Surface | Canonical field | Legacy field | Actual meaning |
|---|---|---|---|
| Shop identity tables and tenant partitions | `shop_id` | `shop_key`, `shop_identity_key` | ShopId; never a credential |
| Runtime HTTP headers | `X-Shop-Id` | `X-Shop-Key` | ShopId; never a credential |
| Runtime business request bodies/query filters | `shop_id` | `shop_key` | ShopId; never a credential |
| Runtime business responses (Bot enabled, AI proxy, traces, image knowledge, etc.) | `shop_id` | `shop_key` | ShopId; never a credential |
| Admin create/rotate authorization response only | `shop_access_key` | `shop_key` | ShopAccessKey, one-time secret compatibility alias |
| Authorization credential storage | `shop_access_key_hash` | `shop_key_hash` | Hash of ShopAccessKey; never return the hash |
| Authorization credential display metadata | `shop_access_key_prefix` | `shop_key_prefix` | Non-secret prefix of ShopAccessKey |
| Windows `ShopContext` | `ShopId` | `ShopKey` | ShopId; legacy property alias |
| Runtime principal association | `runtime_client_id` | `client_id` in old tables | RuntimePrincipalId/FK, not ShopId and not a credential |

The only supported legacy `shop_key` response that contains a credential is the one-time admin authorization create/rotate response. All newly written clients must read `shop_access_key` there. Everywhere else in runtime/business APIs, `shop_key` is a ShopId compatibility alias. The bearer credential is transmitted only in the Authorization header, not in `X-Shop-Key`.

Do not rename historical database columns in-place as part of a semantic cleanup. Add canonical fields and compatibility aliases, then migrate data only under a separately tested, version-gated plan.

## Canonical identity source

The current verified client source is Qianniu `im.login.GetCurrentLoginID` and its `LocalUser.TargetId`. The client derives the stable legacy Shop ID as a deterministic digest of platform + TargetId. Nickname fallback is explicitly unstable and must not be auto-merged with a stable TargetId identity.

Important limitation: the current audit has not proven that TargetId is identical across all main-account/sub-account and store-level contexts. Until the platform exposes a verified store-level ID, two different TargetIds cannot safely be inferred to belong to the same shop merely because their nickname or display name matches. They must be quarantined for an explicit verified mapping; never merge by nickname.

## Cardinality invariants

1. One canonical Shop ID -> at most one active Shop authorization.
2. One access-token hash -> exactly one canonical Shop ID.
3. One runtime principal -> at most one canonical Shop ID (existing unique DB constraint retained).
4. A runtime/CDP session can attach to only one Shop ID at a time; reconnecting cannot create a new Shop ID.
5. No runtime request, client token, or nickname may create/claim a new Shop ID.
6. Shop ID changes are not normal edits. Only an audited migration with a verified platform identity proof may replace a historical ID.

## Current data-plane gap

The authorization registry already enforces uniqueness for `shop_identity_key` and `runtime_client_id`, but several legacy APIs and tables still carry `client_id`/`runtime_client_id` as an internal scope or device association. Knowledge V2's tenant key is already the canonical shop identity, while tenant-client/device tables retain internal client IDs as membership metadata. This is transitional: all reads/writes must resolve and verify the canonical Shop ID first; internal IDs may only identify a runtime principal or device association, never establish ownership independently. A later schema migration must inventory every client-scoped table, add canonical Shop ID references where needed, backfill with verified one-to-one mappings, compare row counts/checksums, dual-read/dual-write under a version gate, and only then retire legacy partition columns.

## Migration safety

- Preserve existing Shop IDs, authorizations, runtime principals, tenant rows, knowledge, messages, rules, orders, and backups.
- Build a read-only inventory of duplicate candidate IDs with their TargetIds, seller names, authorization records, runtime principal IDs, tenant IDs, and data counts.
- If two candidate IDs are proven to be the same shop, select one canonical Shop ID and create an audited alias/migration record. Move all data transactionally with row-count/checksum verification and rollback journal before revoking the old credential.
- If evidence is insufficient, quarantine the conflicting identities and refuse cross-scope requests. never merge on display name/nickname alone; a nickname is not proof that two accounts belong to the same store.
- Do not delete a runtime principal or shop data when deleting/rotating an access token.

## Acceptance

- Repeated login, reconnect, WebView replacement, process restart and computer restart preserve the same Shop ID.
- Multiple windows/sub-accounts for one verified store resolve to that same Shop ID.
- Two different stores remain isolated even if their nicknames match.
- Token rotation/revocation never changes Shop ID.
- The same Shop ID is used by Bot enablement, AI proxy, knowledge, rules, messages, orders, backups, and Web console.
- No API response exposes runtime_client_id as a second shop identity.


## Versioned runtime payload migration status

- Image-knowledge save/sync/legacy-migration payloads accept canonical `shop_id`, legacy `shop_key`, and matching dual fields; conflicting or missing identities are rejected.
- Image chunk-upload session creation accepts canonical `shop_id` and legacy `shop_key`, rejects conflicts, and persists the historical `shop_key` column as ShopId.
- The regular Bot Web conversation sync payload now accepts canonical `shop_id`, continues accepting legacy `shop_key`, rejects conflicting dual values, and normalizes both model properties to the same ShopId. The Windows client sends both fields during the compatibility window. Route-level tenant checks and device registration consume canonical `shop_id`.
- Existing SQL columns, message primary keys, device membership and RuntimePrincipalId associations remain unchanged. These payload fields are **not** ShopAccessKey.


## 2026-12-24 — Bot Web conversation sync payload

The `/api/runtime/v1/bot-web/sync` request body previously required the legacy `shop_key` property even though the Windows client already sent both `shop_id` and `shop_key`. This left the canonical payload contract implicit and allowed route code to continue consuming the legacy alias.

The route now:
- validates canonical `shop_id` and legacy `shop_key` as one identity;
- accepts canonical-only, legacy-only and matching dual-field payloads;
- rejects missing identity and conflicting dual fields before tenant-scoped writes;
- uses normalized `data.shop_id` for ShopId-to-RuntimePrincipalId binding checks, device registration, tenant lookup and command polling;
- preserves the old JSON field and all existing database columns/keys for rolling upgrades.

No ShopAccessKey, authorization state, message key, database schema or historical row is changed by this payload migration.


## 2026-12-24 — Store Rule Cloud Sync

The Windows Store Rule Cloud Sync caller now takes its tenant identifier from `ShopContext.ShopId` for state partitioning, logs, and HTTP identity headers. It dual-sends `X-Shop-Id` and legacy `X-Shop-Key` with the same ShopId; the bearer ShopAccessKey remains in Authorization only. Local revision/hash persistence names and shop-scoped backup layout remain unchanged.


## 2026-12-24 — Image knowledge routes

Image-knowledge save, legacy-migration, and runtime bidirectional sync handlers consume normalized `data.shop_id`; `shop_key` remains an accepted legacy request alias in the Pydantic base model. Runtime header comparison uses canonical ShopId. Response payloads include `shop_id` and retain `shop_key` as an equal compatibility alias. Historical SQLite columns and scope keys remain unchanged.


## 2026-12-24 — Bot Enabled runtime poller

The Windows poller uses canonical ShopId for all in-memory per-shop state and sends the canonical and legacy identity headers with the same ShopId value. Conflict detail parsing prefers `bound_shop_id` and accepts `bound_shop_key` as a legacy alias. ShopAccessKey remains Authorization-only. Historical database and response fields remain compatible.


## 2026-12-24 — Bot Web command claims

The internal command-claim helper uses canonical `shop_id` terminology for its tenant argument and runtime binding check. The stored command payload's historical `shop_key` field remains a ShopId compatibility alias and must exactly equal the canonical argument before a device-scoped command can be claimed. Database schema and command payload format remain unchanged.


## 2026-12-24 — Shop Reception Config

The reception configuration service uses `ShopContext.ShopId` for stable identity validation and cache invalidation. It still scopes file access through the exact `ShopContext` and existing `ShopSettingsScope`, preserving current per-shop profile paths and legacy backup migration. No profile schema or current v3 user data is changed. The pre-existing V1/V2 migration behavior remains intact; only the migration-note terminology now says ShopId.


## 2026-12-24 — Knowledge Center V2 UI scope

Knowledge Center V2 pages use canonical ShopId for their private in-memory shop identity and resolve through `ResolveRuntimeByShopId`. `KnowledgeCenterV2Context.ResolveShopId` is the preferred helper; `ResolveShopKey` remains an alias for older source callers. Historical serialized knowledge-package fields and the attached-window `RequestedShopKey` compatibility input are intentionally unchanged. No storage schema, JSON wire format, path, credential, or shop-isolation boundary changes.


## 2026-12-24 — Native Desk binding

Native Desk ownership and RPA binding use canonical ShopId for all internal map keys, active-HWND values, exact runtime resolution, and cache state. The active CDP session and seller validation remain required. Old method names are preserved only as wrappers that forward the same non-secret ShopId; they do not accept a credential or a separate identity. HWND one-to-one/many-to-one rules and foreground proof are unchanged.


## 2026-12-24 — Knowledge Center V2 shell

Knowledge Center V2 shell and overview routing use canonical ShopId for internal state, exact shop resolution, active-shop comparisons, and tenant-scoped service calls. `RequestedShopKey`, `ResolveShopKey`, and `RequireExactShop` remain compatibility boundaries only and carry ShopId, not ShopAccessKey. Historical persistence, file paths, JSON, and tenant keys remain unchanged.


## 2026-12-24 — Chat History scan UI

The Chat History scan UI uses canonical ShopId for its in-memory scope and exact tenant resolution. It refuses writes unless the seller and resolved ShopId match. Historical import and persistence schema remain unchanged.


## 2026-12-24 — Knowledge Center window

Knowledge Center window creation and optimization-history tenant selection now use canonical ShopId APIs. Explicit compatibility entrypoints preserve old callers and pass the same ShopId value. Historical AI optimization entity and SQLite ShopKey fields are not renamed or migrated.


## 2026-12-26 — Admin audit filters use canonical ShopId

- AI request-history list and export endpoints now accept `shop_id` as the canonical filter.
- The historical `shop_key` query parameter remains supported as a compatibility alias.
- If both parameters are supplied, they must identify the same ShopId; conflicting values return HTTP 422 before any query executes.
- The underlying `ai_request_records.shop_key` and other historical SQLite columns are unchanged. They continue to store ShopId, not ShopAccessKey.
- Conditional-business-advice runtime helpers now use `shop_id` for in-memory/function-level scope variables while preserving the historical `shop_key` SQL column and all persisted key material byte-for-byte.


## 2026-12-26 — Message trace admin filters use canonical ShopId

- Raw message-trace, grouped conversation, detail, CSV export and ZIP package export endpoints accept shop_id as the canonical query filter.
- The historical shop_key query parameter remains a compatibility alias with the same ShopId value.
- Supplying both fields is supported only when they match; mismatched values return HTTP 422 before the database query.
- Message-trace persistence continues to use the historical SQLite shop_key column, which stores ShopId rather than ShopAccessKey.
- The Web admin filter now sends shop_id; detail and export requests use the canonical name. The database schema, stored rows, runtime headers and credential material are unchanged.


## 2026-12-26 — Admin authorization APIs expose canonical ShopId

- Admin shop provisioning, shop listing (including migration-conflict rows), credential rotation and credential revocation responses expose `shop_id` as the canonical business identity.
- Historical `shop_identity_key` response fields remain aliases carrying the exact same non-secret ShopId. `shop_key` in one-time credential responses remains the historical alias for the ShopAccessKey secret and is not an identity field.
- The read-only identity-audit endpoint accepts `shop_id` as its canonical query parameter and retains `shop_identity_key` as a compatibility alias. If both are supplied, they must match or the request returns HTTP 422.
- No authorization hashes, credential prefixes, runtime-principal IDs, SQLite columns, stored values or existing client request contracts are changed by this response/query normalization.


## 2026-12-26 — Admin console provisions with canonical ShopId

- The admin console reads `shop_id` as the canonical identity returned by the shop list, falling back to `shop_identity_key` only for older server responses.
- Both discovered-shop authorization and explicit new-shop provisioning now send `shop_id` in the request body.
- The server continues accepting `shop_identity_key` as a compatibility input alias and rejects mismatched dual values with HTTP 422.
- One-time ShopAccessKey display/copy continues to prefer `shop_access_key` and falls back to the historical `shop_key` credential alias. That fallback is a secret credential only and is never used as the ShopId.
- No SQLite schema, stored data, RuntimePrincipalId mapping, or credential lifecycle behavior is changed.


## 2026-12-26 — Windows client authentication scheme consumption

The Windows ShopTokenBindingService now reads the canonical response field `auth_scheme` first. When connected to an older server that omits this additive field, it maps the unchanged legacy `auth_mode` values (`shop_key`, `shop_key_session`, `legacy_client_token`) to canonical scheme names. The UI's legacy-credential warning is driven by the normalized scheme. The legacy `AuthMode` response/property remains available for compatibility; no credential, ShopId, or RuntimePrincipalId semantics change.
