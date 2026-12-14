# Configuration Sync Consistency Standard

## Purpose

Prevent a successful Windows-local save from being silently replaced by an older cloud snapshot, while also protecting cloud changes that have not yet been acknowledged by Windows.

This standard applies to settings that can be edited on both Windows and Bot Web. It does not turn intentionally cloud-authoritative controls into bidirectional settings.

## Source-of-truth classification

| Module | Direction | Merge / safety model |
|---|---|---|
| AI model endpoint safe settings | Windows ↔ Bot Web | Per-field three-way merge; pending Web value wins same-field conflicts; losing Windows value retained in conflict history |
| Store prompt profile / structured rules | Windows ↔ Bot Web | Profile and stable-rule-ID three-way merge; pending Web value wins same-field conflicts; losing values retained in conflict history |
| Auto-reply rules | Windows ↔ Bot Web | Field-level three-way merge; pending Web value wins same-field conflicts; losing Windows value retained in conflict history |
| Knowledge V2 | Multiple Windows clients ↔ cloud | Revision CAS, record-level repository replacement guard, device receipts and revision history |
| Image knowledge | Windows ↔ cloud / Bot Web | Per-shop delta revisions, dirty local records, tombstones and stale-event rejection |
| Bot total switch | Cloud → Windows, Windows reports observed state | Cloud desired state is authoritative after initial binding |
| Bot Web console controls (pause, message sync, manual reply, interval) | Cloud → Windows, Windows acknowledges applied values | Desired/observed acknowledgement; server-only retention settings remain server-owned |
| Handoff risk-policy rules | Windows local, ShopKey-scoped | Local JSON profile with local backup; no server rules sync |
| Shop reception/business policy | Windows local, ShopKey-scoped | Per-ShopKey profile; local validation and safety gates, no cloud settings mirror |
| WeCom bridge connection credentials | Windows local, ShopKey-scoped | Local connection data; the server handles handoff commands/replies, not a bidirectional settings profile |

Do not apply a generic local-wins or cloud-wins rule to every module. The direction and conflict policy must be explicit for each setting.

## Required state

Every bidirectional settings sync must have:

- **Shop identity**: a stable ShopKey; runtime requests carry X-Shop-Key and are checked against the token-to-shop binding.
- **Base**: the last Windows snapshot accepted by the server, not the latest desired cloud value.
- **Local**: the current persisted Windows snapshot being uploaded.
- **Cloud desired**: the current cloud target, including any pending Web edit.
- **Revision / applied revision**: a monotonic target revision and an acknowledgement that is advanced only after Windows reports the target as observed.
- **Conflict history**: the losing value, winning value, base value, field/record identity and revision. Conflict history must be bounded and visible to an operator.
- **Stable identity for collections**: use endpoint IDs or rule IDs; do not merge by display order or array index. Deletions need tombstones or explicit deletion conflict handling.

Credentials and other secrets must not be added to safe settings payloads merely to make synchronization easier.

## Three-way merge rules

For each scalar field (or stable-ID record field), compare base, local, and cloud:

1. Only local changed: adopt local into the cloud desired snapshot.
2. Only cloud changed: retain cloud desired.
3. Both changed to the same value: accept that value.
4. Both changed differently:
   - If the cloud revision is still pending application, retain the cloud value.
   - Otherwise, retain the latest Windows-observed value.
   - In either case, persist the losing value and the base value as an unresolved conflict. Never silently discard it.

For collection records:

- A local-only addition and a cloud-only addition with different stable IDs must both survive.
- A local deletion against an unchanged cloud record is a local deletion.
- A cloud deletion against an unchanged local record is a cloud deletion.
- Delete-versus-edit and same-ID add/edit conflicts must be recorded with both snapshots.
- If the collection exceeds supported limits after merging, reject the merge without applying a partial result.
- Schema-version metadata is monotonic; a stale cloud profile must never downgrade a newer local schema.

## Sync transaction and client-apply sequence

1. Enter the correct ShopSettingsScope and load the persisted local snapshot.
2. Send the snapshot, its known revision, and the shop identity.
3. The server begins an atomic write transaction, reloads the latest row, validates the shop binding and performs the merge against the stored base.
4. The server persists the new desired snapshot, the new Windows base snapshot, revision and conflict history together.
5. The client re-reads local persisted state before applying the response:
   - If local state still matches the request snapshot, apply the response.
   - If local state changed while the request was in flight, skip the stale response and retry on the next cycle.
6. Before a cloud response overwrites local data, create the module's existing local backup where supported.
7. Acknowledgement advances only after a subsequent Windows report matches the desired revision.
8. A failed request, failed backup, failed apply or revision conflict must not advance the local acknowledged revision.

Web editors must send expected_revision. The server must compare it inside the same SQLite BEGIN IMMEDIATE transaction that writes the new target. A stale editor receives HTTP 409 and must not overwrite the newer cloud state.

## Module implementation notes

### AI model endpoint settings

- current_settings_json is the last Windows observation and acts as the base.
- _reconcile_desired performs field-level merge against the stored desired settings.
- conflicts_json preserves same-field losing values.
- The runtime endpoint requires a matching X-Shop-Key.
- The Windows client compares each live field with the request snapshot before applying the cloud response.
- AiEndpointStore.UpdateEndpoints serializes cloud apply with local saves.

### Store rules

- windows_profile_json is the full last Windows observation and survives client process restarts.
- _merge_rule_profiles merges top-level fields and rules by stable Id.
- conflicts_json preserves profile-field, rule-field and delete/edit conflicts.
- Web saves use revision CAS.
- The Windows client backs up before cloud apply and skips a response if the local profile changed while the request was in flight.

### Auto-reply rules

- The PR #618 merge base remains the previous Windows current_settings_json snapshot.
- Web saves use revision CAS.
- Same-field conflicts are stored in conflicts_json and exposed in the Web settings view.
- The Windows client skips a response if the current local settings differ from the request snapshot.
- Schema upgrades continue to adopt only newly introduced fields from Windows and preserve pending Web edits in existing fields.

### Knowledge V2 and image knowledge

Keep their existing stronger record-level protocols:

- Knowledge V2 uses revision compare-and-swap, per-record IDs, and TryReplaceAllIfUnchanged before replacing the local repository.
- Image knowledge uses SyncDirty, CloudRevision, base revisions and tombstones; stale cloud events must never resurrect a newer local deletion.

Do not replace these protocols with a whole-profile overwrite.

## Regression matrix

Each bidirectional module must cover the applicable cases below:

| Scenario | Required result |
|---|---|
| Local save followed by repeated polling | Local value remains present; no revert to the previous cloud snapshot |
| Client close and reopen | Base/revision survives and the local save remains |
| Process restart | Server and client metadata reconstruct the same merge state |
| Cloud changes first, then Windows changes | Unrelated local changes merge; pending cloud changes remain |
| Windows changes first, then cloud changes | Unrelated cloud changes merge; local changes remain |
| Both sides change different fields | Both changes survive |
| Both sides change the same field differently | Deterministic winner plus a recoverable conflict copy |
| Local and cloud add different collection items | Both stable IDs survive |
| Delete versus edit | Conflict/tombstone prevents silent resurrection or loss |
| Local save during an in-flight request | Stale response is skipped |
| Apply or network failure | No false acknowledgement; retry is safe |
| Two shops use the same endpoint/rule IDs | State remains isolated by token binding and ShopKey |
| Client schema upgrade/downgrade | Unsupported fields are not overwritten or falsely acknowledged |

## Explicit non-goals

Cloud-authoritative controls such as Bot total switch and Bot Web remote pause are not automatically converted into bidirectional settings. Their local state is an observed/applied status, not a competing desired value. Any change to that ownership model requires a separate product decision and tests.

A module may be marked complete only when its direction, base snapshot, conflict policy, shop binding, in-flight apply guard and regression cases are all documented and tested.
