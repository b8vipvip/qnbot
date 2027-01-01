from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_v2_cloud_replay_backs_up_before_any_shop_scoped_replace():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    apply = service[
        service.index("if(!string.Equals(mergedFingerprint,latestFingerprint"):
        service.index('PersistState(shop,state,cloudRevision,cloudFingerprint,records,(string)root["transport_digest"]);', service.index("if(!string.Equals(mergedFingerprint,latestFingerprint"))
    ]

    assert "Backup(shop,latestLocal,cloudRevision)" in apply
    assert "TryReplaceAllWithAtomicMergeProofs" in apply
    assert apply.index("Backup(shop,latestLocal,cloudRevision)") < apply.index("TryReplaceAllWithAtomicMergeProofs")
    assert "return;" in apply




def test_v2_cloud_conflicts_preserve_local_facts_as_disabled_review_candidates():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    merge = service[
        service.index("internal static List<KnowledgeV2Record> MergeCloudAndLocal"):
        service.index("private static void AddUnique")
    ]
    candidate = service[
        service.index("private static void AddCandidate"):
        service.index("private static void AddUnique")
    ]

    assert "MergeCloudAndLocalWithProof(records,latestLocal,true,state.Baseline,shop.DisplayName,atomicMerges)" in service
    assert "FindIndependentAtomicMerge" in merge
    assert "ChooseDistinctMergeWitnesses" in service
    assert "TryBuildIndependentAtomicMerge" in service
    assert "cloud_sync_conflict_candidate" in candidate
    assert "candidate.Enabled=false;" in candidate
    assert 'candidate.Status="candidate";' in candidate
    assert "candidate.SourceId=originalId" in candidate
    assert "AddCandidate(merged, mergedIds, local, id)" in merge

def test_v2_cloud_replacement_uses_atomic_repository_compare_and_swap_without_v1_mirror():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    method = repository[
        repository.index("internal static bool TryReplaceAllIfUnchanged"):
        repository.index("internal static int ResumePortableImport")
    ]

    assert "lock(state.Sync)" in method
    assert "ComputeCloudSyncFingerprint(current)" in method
    assert "if(!string.Equals(currentFingerprint,expectedFingerprint??string.Empty" in method
    assert method.index("if(!string.Equals(currentFingerprint") < method.index("state.Db.ReplaceRecordsInTransaction")
    assert "state.Db.ReplaceRecordsInTransaction" in method
    assert "KnowledgeEngineV2Service.ReplaceSnapshot(seller,normalized)" in method
    assert "MirrorAllToLegacy" not in method
    assert "BotFeatureStore.SaveKnowledgeBase" not in method


def test_v2_cloud_sync_uses_same_canonical_fingerprint_for_persistence_and_compare():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    normalized = " ".join(service.split())

    assert "KnowledgeEngineV2Repository.ComputeCloudSyncFingerprint(records)" in service
    assert "new ShopScopedSettingsStore(shop, Paths)" in normalized
    assert "store.TryGetString(FingerprintKey, out fingerprint)" in normalized
    persist = service[
        service.index("private static void PersistState"):
        service.index("internal static List<KnowledgeV2Record> MergeCloudAndLocal")
    ]
    assert "store.MergeValues(new Dictionary<string,string>(StringComparer.Ordinal)" in persist
    assert "{ RevisionKey, revision }" in persist
    assert "{ FingerprintKey, fingerprint }" in persist
    assert "store.SetString(" not in persist
    assert "private static State LoadState(ShopContext shop)" in service
    assert "private static void PersistState(ShopContext shop, State state, int targetRevision, string targetFingerprint," in service
    assert "JsonConvert.SerializeObject(projection, Formatting.None)" in repository
    assert "sha.ComputeHash(Encoding.UTF8.GetBytes(json))" in repository



def test_v2_cloud_sync_checkpoint_advances_only_after_persisted_values_are_verified():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    persist = service[
        service.index("private static void PersistState"):
        service.index("internal static List<KnowledgeV2Record> MergeCloudAndLocal")
    ]
    sync = service[
        service.index("private static async Task SyncOnce"):
        service.index("private static State LoadState")
    ]
    normalized_persist = " ".join(persist.split())
    verify = normalized_persist.index("if (!store.TryGetString(RevisionKey")
    revision_advance = normalized_persist.index("state.Revision = Math.Max(0, targetRevision);")
    fingerprint_advance = normalized_persist.index("state.Fingerprint = targetFingerprint ?? string.Empty;")
    assert verify < revision_advance < fingerprint_advance
    assert "store.MergeValues(new Dictionary<string,string>(StringComparer.Ordinal)" in persist
    assert "{ RevisionKey, revision }" in persist
    assert "{ FingerprintKey, fingerprint }" in persist
    assert "store.SetString(" not in persist
    assert 'PersistState(shop,state,cloudRevision,cloudFingerprint,records,(string)root["transport_digest"]);' in sync
    assert 'PersistState(shop,state,cloudRevision,localFingerprint,local,(string)root["transport_digest"]);' in sync
    assert "state.Revision=cloudRevision;" not in sync
    assert "state.Fingerprint=Fingerprint(records);" not in sync

def test_v2_cloud_sync_publishes_privacy_safe_revision_and_fingerprint_diagnostics():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    snapshot = service[
        service.index("private static void WriteDiagnosticsSnapshot"):
        service.index("private static string Fingerprint(")
    ]

    assert 'knowledge-v2-sync-snapshot.json' in snapshot
    assert '["schemaVersion"]=1' in snapshot
    assert '["processStartTimeUtcTicks"]=processStartTicks' in snapshot
    assert '["shopRef"]=state.ShopRef' in snapshot
    assert '["cloudRevision"]=state.Revision' in snapshot
    assert '["localFingerprintPrefix"]' in snapshot
    assert '["cloudFingerprintPrefix"]' in snapshot
    assert '["converged"]=state.LastConverged' in snapshot
    assert '["lastSuccessUtc"]' in snapshot
    assert '["lastStatus"]' in snapshot
    assert "File.Replace(temp,path,null)" in snapshot
    assert '"records"' not in snapshot
    assert '"ShopKey"' not in snapshot
    assert '"seller"' not in snapshot
    assert '"answer"' not in snapshot



def test_v2_cloud_sync_in_memory_checkpoint_and_diagnostic_snapshot_share_one_lock():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    persist = service[
        service.index("private static void PersistState"):
        service.index("private static string RecordContentFingerprint")
    ]
    normalized = " ".join(persist.split())
    assert "lock (state.SyncRoot)" in persist
    assert "state.Revision = Math.Max(0, targetRevision);" in normalized
    assert "state.Fingerprint = targetFingerprint ?? string.Empty;" in normalized

def test_v2_cloud_replacement_clears_rows_and_writes_corpus_metadata_in_one_sqlite_transaction():
    helper = read("src/BotLib/Db/Sqlite/SQLiteHelper.cs")
    replace = helper[
        helper.index("public void ReplaceRecordsInTransaction"):
        helper.index("public int DeleteInTransaction")
    ]
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    method = repository[
        repository.index("internal static bool TryReplaceAllIfUnchanged"):
        repository.index("internal static int ResumePortableImport")
    ]

    assert "conn.RunInTransaction" in replace
    assert "conn.DeleteAll(table)" in replace
    assert "conn.InsertOrReplace(record)" in replace
    assert "state.Db.ReplaceRecordsInTransaction(" in method
    assert "replacementRows.Add(new KnowledgeV2MetaRow" in method
    assert "state.Db.ClearTable(" not in method
    assert "state.Db.SaveRecordsInTransaction(" not in method

def test_v2_full_package_import_uses_the_same_atomic_replace_primitive():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    replace_all = repository[
        repository.index("public static void ReplaceAll"):
        repository.index("internal static string ComputeCloudSyncFingerprint")
    ]

    assert "state.Db.ReplaceRecordsInTransaction(" in replace_all
    assert "replacementRows.Add(new KnowledgeV2MetaRow" in replace_all
    assert "state.Db.ClearTable(" not in replace_all
    assert "state.Db.SaveRecordsInTransaction(" not in replace_all

def test_v2_repository_rejects_seller_mismatch_inside_an_explicit_shop_scope():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    resolve = repository[
        repository.index("private static ShopContext ResolveShopRequired"):
        repository.index("private static double Clamp")
    ]

    assert "var current = ShopSettingsScope.Current;" in resolve
    assert "DirectOrderIdentityResolver.IdentityEquals(current.SellerNick, seller)" in resolve
    assert "DirectOrderIdentityResolver.IdentityEquals(current.DisplayName, seller)" in resolve
    assert "已拒绝跨店访问" in resolve
    assert "ShopContextLocator.ResolveBySellerNick(seller)" in resolve

def test_delete_tombstones_remain_in_cloud_snapshots_and_are_accepted_by_runtime_sync():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    delete = repository.split("public static bool Delete(", 1)[1].split(
        "public static void ReplaceAll(", 1
    )[0]
    sync = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    api = read("services/api-control-plane/knowledge_v2_sync.py")

    assert "tombstone.Enabled = false;" in delete
    assert 'tombstone.Status = "deleted";' in delete
    assert "tombstone.Answer =" not in delete
    assert "SaveRecordsInTransaction(new List<object> { ToRow(tombstone), revision });" in delete
    assert "var local=KnowledgeEngineV2Repository.LoadAll(shop.DisplayName);" in sync
    assert 'payload["records"]=JArray.FromObject(local);' in sync
    assert '"Enabled","Status"' in api
    assert "not isinstance(answer,str)" in api
    assert "not answer.strip()" in api


def test_v2_cloud_merge_compares_every_semantic_field_and_preserves_monotonic_metadata():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    merge = service[
        service.index("internal static List<KnowledgeV2Record> MergeCloudAndLocal"):
        service.index("private static void AddUnique")
    ]
    compare = service[
        service.index("private static bool SameList"):
        service.index("private static KnowledgeV2Record CloneRecord")
    ]

    assert "MergeRecordMetadata(cloud, local)" in merge
    for field in (
        "ShortAnswer", "Subject", "Predicate", "Entities", "Aliases",
        "Conditions", "Exclusions", "RequiredContext", "ProductIds",
        "RiskLevel", "SourceType", "SourceId", "Authority", "Confidence",
    ):
        assert f"left.{field}" in compare and f"right.{field}" in compare
    assert "left.Enabled==right.Enabled" in compare
    assert "left.Status" in compare
    assert "left.Type" in compare
    assert "left.Intent" in compare
    assert "SequenceEqual" in compare
    metadata = compare[compare.index("private static void MergeRecordMetadata"):]
    for field in ("UseCount", "AcceptedCount", "CorrectionCount", "WithdrawCount"):
        assert f"target.{field}=Math.Max" in metadata
    assert "target.LastVerifiedAt=source.LastVerifiedAt" in metadata


def test_cloud_revision_reset_backs_up_local_corpus_and_restarts_safe_reconciliation():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    sync = service[
        service.index("private static async Task SyncOnce"):
        service.index("private static State LoadState")
    ]
    rollback = sync[
        sync.index("if(cloudRevision<state.Revision)"):
        sync.index("if(cloudRevision>state.Revision && !snapshotAcknowledged)")
    ]

    assert "Backup(shop,local,cloudRevision)" in rollback
    assert "PersistState(shop,state,0,string.Empty)" in rollback
    assert 'state.LastStatus="cloud_revision_reset_reconcile"' in rollback
    assert "return;" in rollback
    assert "re-negotiate" in rollback or "重新协商" in rollback



def test_verified_human_evidence_is_deduplicated_across_different_device_record_ids():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    merge = service[
        service.index("internal static List<KnowledgeV2Record> MergeCloudAndLocal"):
        service.index("private static void AddUnique")
    ]
    assert "recordsByHumanEvidence" in merge
    assert "AutoPublishedEvidenceKey(record)" in merge
    assert "AutoPublishedEvidenceKey(local)" in merge
    assert "KnowledgeV2AuthorityPolicy.IsAutoPublishedHumanEvidenceSource(record.SourceType)" in merge
    assert "SameRecordContent(existingEvidence, record)" in merge
    assert "SameRecordContent(evidenceRecord, local)" in merge
    assert "AddUnique(merged, mergedIds, duplicate)" in merge
    assert "cloudById[duplicate.Id] = duplicate" in merge
    assert "AddCandidate(merged, mergedIds, local, local.Id)" in merge
    assert "if (preserveLocalOnly || IsDeleteTombstone(local))" in merge
    # The deterministic human-evidence SourceId, not a random record ID, is the cross-device dedupe key.
    assert "return (record.SourceId ?? string.Empty).Trim();" in merge


def test_two_device_knowledge_v2_comparator_requires_fresh_converged_fingerprints_and_no_pii():
    script = read("scripts/Compare-QnBotKnowledgeV2Devices.ps1")
    assert "KnowledgeV2SyncSnapshotStatus -eq 'fresh'" in script
    assert "KnowledgeV2ShopStates" in script
    assert "DeviceAShopRef" in script
    assert "DeviceBShopRef" in script
    assert "CloudRevision" in script
    assert "LocalFingerprintPrefix" in script
    assert "CloudFingerprintPrefix" in script
    assert "Converged" in script
    assert "Syncing" in script
    assert "Device A shop is not syncing" in script
    assert "Device B shop is not syncing" in script
    assert "MaxSampleSkewMinutes" in script
    assert "MaxSampleAgeMinutes" in script
    assert "Device A sample is recent" in script
    assert "Device B sample is recent" in script
    assert "Each local fingerprint matches its cloud fingerprint" in script
    assert "RawShopKeysIncluded = $false" in script
    assert "BuyerMessagesIncluded = $false" in script
    assert "KnowledgeContentIncluded = $false" in script
    assert "ShopRef aliases are not compared across devices" in script




def test_acceptance_uses_same_process_local_hmac_shop_alias_and_current_sample():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    learning = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    server = read("src/Bot/ChromeNs/MyWebSocketServer.cs")
    script = read("scripts/Compare-QnBotKnowledgeV2Devices.ps1")
    service_normalized = " ".join(service.split())
    learning_normalized = " ".join(learning.split())
    assert 'ShopRef = MyWebSocketServer.RuntimeAcceptanceDiagnosticRef("shop", shop.ShopKey)' in service_normalized
    assert '["shopRef"]=MyWebSocketServer.RuntimeAcceptanceDiagnosticRef("shop",report.ShopKey)' in learning_normalized
    assert "internal static string RuntimeAcceptanceDiagnosticRef" in server
    assert "state.LastConverged = false;" in service_normalized
    assert "$latest = $systemRows |" in script
    assert "latest system sample has no fresh" in script
    assert "CSV" in script and "Get-FileHash" in script
    assert "Device A last sync succeeded" in script

def test_own_upload_ack_preserves_edits_and_deletes_made_during_http_request():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    sync = service[service.index("private static async Task SyncOnce"):service.index("private static State LoadState")]
    assert "snapshotAcknowledged=string.Equals(cloudFingerprint,localFingerprint,StringComparison.Ordinal)" in sync
    assert "if(cloudRevision>state.Revision && !snapshotAcknowledged)" in sync
    assert sync.index("if(cloudRevision>state.Revision && !snapshotAcknowledged)") < sync.index("MergeCloudAndLocalWithProof(records,latestLocal")
    ack = sync[sync.index("// Same-revision responses"):]
    assert "if(!snapshotAcknowledged)" in ack
    assert ack.index("throw new InvalidOperationException") < ack.index('PersistState(shop,state,cloudRevision,localFingerprint,local,(string)root["transport_digest"])')
    assert "KnowledgeEngineV2Repository.LoadAll(shop.DisplayName)" in ack
    assert "afterRequestFingerprint,localFingerprint" in ack
    assert "TryReplaceAllIfUnchanged" not in ack
    assert "TryReplaceAllWithAtomicMergeProofs" not in ack
    assert "revisionToken.Type!=JTokenType.Integer" in sync
    assert 'root["records"] as JArray' in sync
    assert "records.Any(x=>x==null)" in sync


def test_cloud_fingerprint_covers_all_persisted_record_fields():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    fingerprint = repository.split("internal static string ComputeCloudSyncFingerprint", 1)[1].split("internal static bool TryReplaceAllIfUnchanged", 1)[0]
    for field in ("Id", "Type", "Title", "Intent", "Subject", "Predicate", "Entities", "Aliases", "Answer",
                  "ShortAnswer", "Conditions", "Exclusions", "RequiredContext", "ProductIds", "RiskLevel",
                  "SourceType", "SourceId", "Authority", "Confidence", "UseCount", "AcceptedCount",
                  "CorrectionCount", "WithdrawCount", "Enabled", "Status", "CreatedAt", "UpdatedAt", "LastVerifiedAt"):
        assert f"x.{field}" in fingerprint
    assert ".OrderBy(x=>x.Id,StringComparer.Ordinal)" in fingerprint


def test_concurrent_explicit_delete_wins_without_resurrecting_cloud_or_local_answer():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    merge = service.split("internal static List<KnowledgeV2Record> MergeCloudAndLocal", 1)[1].split(
        "private static bool IsDeleteTombstone", 1
    )[0]
    assert "IsDeleteTombstone(local)" in merge
    assert "IsDeleteTombstone(cloud)" in merge
    assert "var tombstone = CloneRecord(local);" in merge
    assert "var index = merged.IndexOf(cloud);" in merge
    assert "merged[index] = tombstone;" in merge
    assert "AddCandidate(merged, mergedIds, cloud, id);" in merge
    assert "AddCandidate(merged, mergedIds, local, id);" in merge


def test_concurrent_delete_wins_across_different_ids_for_same_verified_human_evidence():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    merge = service[
        service.index("internal static List<KnowledgeV2Record> MergeCloudAndLocal"):
        service.index("private static bool IsDeleteTombstone")
    ]
    evidence = merge.split(
        "if (evidenceId.Length > 0 && recordsByHumanEvidence.TryGetValue(evidenceId, out evidenceRecord))",
        1
    )[1].split("if (preserveLocalOnly || IsDeleteTombstone(local))", 1)[0]
    assert "IsDeleteTombstone(local) && !IsDeleteTombstone(evidenceRecord)" in evidence
    assert "AddCandidate(merged, mergedIds, evidenceRecord, evidenceRecord.Id);" in evidence
    assert "var tombstone = CloneRecord(local);" in evidence
    assert "mergedIds.Remove((evidenceRecord.Id ?? string.Empty).Trim());" in evidence
    assert "merged[evidenceIndex] = tombstone;" in evidence
    assert "cloudById.Remove((evidenceRecord.Id ?? string.Empty).Trim());" in evidence
    assert "recordsByHumanEvidence[evidenceId] = tombstone;" in evidence
    assert "IsDeleteTombstone(evidenceRecord) && !IsDeleteTombstone(local)" in evidence
    assert "AddCandidate(merged, mergedIds, local, local.Id);" in evidence


def test_knowledge_v2_sync_isolates_profile_failures_per_shop():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    queue_all = service.split("private static void QueueAll()", 1)[1].split(
        "private static void Queue(ShopContext shop)", 1
    )[0]
    assert "var profileList = (profiles ?? new List<ShopProfile>()).Where(x => x != null).ToList();" in queue_all
    assert "for (var profileOffset = 0; profileOffset < profileList.Count; profileOffset++)" in queue_all
    assert "try" in queue_all
    assert "Queue(shop);" in queue_all
    assert "catch (Exception ex)" in queue_all
    assert "跳过异常店铺并继续处理其他店铺" in queue_all
    assert "Profiles.GetAll()" in queue_all


def test_server_revision_action_allowlist_covers_all_windows_revision_actions():
    server = read("services/api-control-plane/knowledge_v2_sync.py")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    allowlist = server.split("_REVISION_ACTIONS =", 1)[1].split("\n", 1)[0]

    for action in (
        "create", "apply", "rollback", "buyer_direct_apply", "buyer_direct_rollback",
        "delete", "enable", "disable", "bulk_edit", "image_knowledge_deleted",
        "image_knowledge_disabled", "image_evidence_withdrawn",
    ):
        assert f'"{action}"' in allowlist
    assert 'Action = "bulk_edit"' in repository
    assert 'Action = "image_evidence_withdrawn"' in repository
    assert '"image_knowledge_deleted"' in repository
    assert '"image_knowledge_disabled"' in repository


def test_cloud_cas_fingerprint_does_not_use_lossy_faq_normalization():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    fingerprint = repository.split("internal static string ComputeCloudSyncFingerprint", 1)[1].split("internal static bool TryReplaceAllIfUnchanged", 1)[0]
    assert "SHA256.Create()" in fingerprint
    assert "Encoding.UTF8.GetBytes(json)" in fingerprint
    assert "KnowledgeAiService.ContentHash" not in fingerprint
    assert "NormalizeQuestion" not in fingerprint
    assert "JsonConvert.SerializeObject(projection, Formatting.None)" in fingerprint


def test_delete_evidence_normalization_keeps_all_device_ids_and_handles_clean_cloud_pull():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    merge = service.split("internal static List<KnowledgeV2Record> MergeCloudAndLocal", 1)[1].split("private static HashSet<string> DeletedEvidenceKeys", 1)[0]
    assert "DeletedEvidenceKeys(cloudInput.Concat(localInput))" in merge
    assert "cloudRecords = NormalizeEvidenceDeletes(cloudInput, deletedEvidence)" in merge
    assert "localRecords = NormalizeEvidenceDeletes(localInput, deletedEvidence)" in merge
    assert "IsDeleteTombstone(record) ? string.Empty : AutoPublishedEvidenceKey(record)" in merge
    assert "IsDeleteTombstone(local) ? string.Empty : AutoPublishedEvidenceKey(local)" in merge
    assert "if (preserveLocalOnly || IsDeleteTombstone(local))" in merge
    normalize = service.split("private static List<KnowledgeV2Record> NormalizeEvidenceDeletes", 1)[1].split("private static bool IsDeleteTombstone", 1)[0]
    assert "CloneRecord(record)" in normalize
    assert "tombstone.Enabled = false" in normalize
    assert 'tombstone.Status = "deleted"' in normalize
    assert "tombstone.Id =" not in normalize
    assert ": MergeCloudAndLocal(records, Enumerable.Empty<KnowledgeV2Record>(), preserveLocalOnly:true)" in service
    assert "NormalizeEvidenceDeletes(local, DeletedEvidenceKeys(local))" in service

def test_cloud_duplicate_evidence_keeps_existing_ids_without_tombstoning_canonical_record():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    merge = service.split("internal static List<KnowledgeV2Record> MergeCloudAndLocal", 1)[1]
    duplicate = merge.split("var duplicate = CloneRecord(record);", 1)[1].split("continue;", 1)[0]
    assert 'duplicate.Status = "candidate"' in duplicate
    assert "duplicate.Enabled = false" in duplicate
    assert "duplicate.Id =" not in duplicate
    assert "cloudById[duplicate.Id] = duplicate" in duplicate
    assert "preserveLocalOnly:true" in service

def test_conflict_candidate_identity_is_stable_across_usage_metadata_changes():
    source = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    candidate = source.split("private static void AddCandidate",1)[1].split("private static void AddUnique",1)[0]
    assert "identity.UseCount = identity.AcceptedCount = identity.CorrectionCount = identity.WithdrawCount = 0" in candidate
    assert "identity.CreatedAt = identity.UpdatedAt = identity.LastVerifiedAt = DateTime.MinValue" in candidate
    assert "Fingerprint(new[]{identity})" in candidate
    assert "!IsDeleteTombstone(existing)" in candidate

def test_cloud_replay_preserves_unknown_timestamps_without_fabricating_verification():
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    clone = repo.split("private static KnowledgeV2Record CloneAndNormalize(",1)[1].split("private static List<string> AddPreferredAlias",1)[0]
    for field in ("CreatedAt","UpdatedAt","LastVerifiedAt"):
        assert "clone."+field+" = " in clone
    assert "if (verifiedAt != DateTime.MinValue)" not in clone
    normalize = repo.split("private static void NormalizeForSave(",1)[1].split("private static List<string> NormalizeList(",1)[0]
    assert "record.LastVerifiedAt = record.UpdatedAt" not in normalize



def test_cloud_three_way_merge_keeps_independent_same_id_edits_and_persists_record_baseline():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    normalized = " ".join(service.split())
    assert "{ BaselineKey, baselineJson }" in service
    assert "store.TryGetString(BaselineKey, out baselineJson)" in normalized
    assert 'stored["fingerprint"] == fingerprint' in service
    assert "state.Baseline = baseline;" in normalized
    assert "state.Baseline.Count == 0 && !state.BaselineCacheSkipped" in normalized
    merge = service.split("internal static List<KnowledgeV2Record> MergeCloudAndLocal",1)[1].split("private static HashSet<string> DeletedEvidenceKeys",1)[0]
    assert "if (localUnchanged && !cloudUnchanged)" in merge
    assert "if (cloudUnchanged && !localUnchanged)" in merge
    assert "merged[index]=replacement" in merge
    assert merge.index("if (cloudDeleted && !localDeleted)") < merge.index("if (cloudUnchanged && !localUnchanged)")
    assert "duplicate.SourceId=local.Id;" in merge
    assert "AddUnique(merged,mergedIds,duplicate)" in merge


def test_steady_state_cloud_checkpoint_does_not_rehash_and_concurrent_demotion_wins():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    normalized = " ".join(service.split())
    assert "state.BaselinePersisted && state.Revision == Math.Max(0, targetRevision)" in normalized
    assert "state.BaselinePersisted = true;" in normalized
    assert "if (!local.Enabled && cloud.Enabled)" in normalized
    assert "merged[index]=inactive" in normalized

def test_concurrent_conflicting_edits_do_not_publish_arbitrary_cloud_winner():
    code = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    gate = code[code.index("if (baseline != null && baseline.ContainsKey(id) && cloud.Enabled && local.Enabled"):code.index("// Concurrent demotion and edit")]
    assert "SameBusinessClaims(cloud, local)" in gate
    assert "AddCandidate(merged, mergedIds, local, id)" in gate
    assert 'cloud.Enabled = false' in gate
    assert 'cloud.Status = "candidate"' in gate
    assert 'cloud.Type = "learning_candidate"' in gate






def test_paged_transport_baseline_uses_compact_128_bit_record_hashes():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    assert "ValidTransportRecordFingerprint" in service
    assert "Fingerprint(new[] { record }).Substring(0, 32)" in service
    content_baseline = service[
        service.index("private static string RecordContentFingerprint"):
        service.index("private static Dictionary<string,BaselineEntry> BuildRecordBaseline")
    ]
    assert "Fingerprint(new[]{identity}).Substring(0,32)" in content_baseline
    build = service[
        service.index("private static Dictionary<string,BaselineEntry> BuildRecordBaseline"):
        service.index("internal static void GetKnowledgeV2CloudSyncCacheMetrics")
    ]
    assert "CombinedHash = RecordContentFingerprint(record)" in build
    assert "TransportRecordFingerprint(record)" in build
    assert "internal struct BaselineEntry" in service
    assert "Dictionary<string,BaselineEntry> Baseline" in service
    assert "public Dictionary<string,string> TransportBaseline" not in service
    assert "state.TransportBaseline" not in service
    load = service[service.index("private static State LoadState"):service.index("private static void PersistState")]
    assert 'stored["baseline_version"]' in load
    assert "CombinedHash = (string)item.Value" in load
    assert "storedRecords.Properties()" in load
    assert "ToObject<Dictionary<string,string>>()" not in load
    assert "((string)item.Value).Substring(0, 32)" in load
    assert "transport_records" in load
    assert "HasCompleteTransportBaseline(baseline, baseline.Count)" in load
    persist = service[service.index("private static void PersistState"):service.index("private static string RecordContentFingerprint")]
    assert '["baseline_version"] = 2' in persist
    assert "item.Value.CombinedHash" in persist
    assert '"transport_records"' not in persist
    assert "GetKnowledgeV2CloudSyncCacheMetrics" in service

def test_multi_shop_cache_reports_real_process_memory_alongside_estimates():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    assert "GetSnapshotCacheMetrics()" in index
    assert "process.PrivateMemorySize64" in index
    assert "process.WorkingSet64" in index
    assert "EstimatedSnapshotBytes" in index
    assert "EstimatedWorkingMemoryBytes" in index
    assert "EstimatedCloudSyncBaselineBytes" in index
    assert "CloudSyncBaselineRecordCount" in index
    assert "EstimatedTotalCacheBytes = snapshotBytes + workingBytes + settingsBytes + cloudSyncBaselineBytes" in index
    assert "GetKnowledgeV2CloudSyncCacheMetrics" in cloud
    assert "estimatedBaselineBytes += 144L" in cloud
    assert "WorkingMemoryEntryCount" in index
    assert "EstimateWorkingMemoryCacheBytes" in index
    assert "LogSnapshotCacheMetrics()" in index
    assert "TimeSpan.FromMinutes(10)" in index

def test_windows_suite_exercises_commutative_atomic_three_way_merge_and_same_fact_conflict():
    script = read("tests/windows/test-knowledge-v2-fact-scope.ps1")
    assert "TryBuildIndependentAtomicMerge" in script
    assert "different atomic facts merge from the same baseline" in script
    assert "three-way atomic merge applies both edits" in script
    assert "same atomic fact cannot be auto-merged" in script






def test_three_way_metadata_merge_keeps_recent_provenance_from_both_devices():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    metadata = service.split("private static void MergeRecordMetadata", 1)[1].split(
        "private static KnowledgeV2Record CloneRecord", 1
    )[0]
    helper = service.split("private static List<string> MergeEvidenceReferences", 1)[1].split(
        "private static void MergeRecordMetadata", 1
    )[0]
    assert "MergeEvidenceReferences(" in metadata
    assert "source.UpdatedAt >= target.UpdatedAt" in metadata
    assert "while (selected.Count < 32" in helper
    assert "sourceIsNewer ? source : target" in helper
    assert "sourceIsNewer ? target : source" in helper
    assert "selected.Reverse()" in helper
    assert ".Take(32).ToList()" not in metadata


def test_three_way_merge_unions_provenance_only_when_image_scope_is_compatible():
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    metadata = cloud.split("private static void MergeRecordMetadata",1)[1].split("\n        private static ",1)[0]
    applicability_start = repository.index("internal static string AtomicApplicabilitySignature")
    applicability_end = repository.index("internal static bool TryBuildHistoricalAtomRestore", applicability_start)
    applicability = repository[applicability_start:applicability_end]
    for prop in ("EvidenceImageKnowledgeIds", "EvidenceImageMessageRefs", "EvidenceOrderRefs"):
        assert "target." + prop in metadata
        assert "source." + prop in metadata
    assert "record.EvidenceImageKnowledgeIds" in applicability
    assert "record.EvidenceImageMessageRefs" in applicability
    assert "record.EvidenceOrderRefs" in applicability
    assert "record.SourceType" in applicability
    assert "AtomicApplicabilitySignature(baseline)" in cloud

def test_cloud_baseline_materialization_avoids_duplicate_full_size_dictionaries():
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    load = cloud.split("private static State LoadState", 1)[1].split(
        "private static void PersistState", 1
    )[0]
    persist = cloud.split("private static void PersistState", 1)[1].split(
        "private static string RecordContentFingerprint", 1
    )[0]
    build = cloud.split("private static Dictionary<string,BaselineEntry> BuildRecordBaseline", 1)[1].split(
        "internal static void GetKnowledgeV2CloudSyncCacheMetrics", 1
    )[0]
    assert "ToObject<Dictionary<string,string>>()" not in load
    assert "storedRecords.Properties()" in load
    assert "transportRecords.Property(item.Name)" in load
    assert "baseline.ToDictionary" not in persist
    assert "var serializedRecords = new JObject()" in persist
    assert "foreach (var item in baseline)" in persist
    assert ".GroupBy(" not in build
    assert "baseline.ContainsKey(record.Id)" in build
    assert "baseline.Add(record.Id" in build

def test_windows_runtime_merge_covers_delete_wins_for_independent_human_evidence_ids():
    script = read("tests/windows/test-knowledge-v2-sqlite-recovery.ps1")
    assert "MergeCloudAndLocal" in script
    assert "Local delete tombstone wins across independently generated cloud evidence IDs" in script
    assert "Original local tombstone ID is preserved during evidence-key delete reconciliation" in script
    assert "Cloud delete tombstone wins across independently generated local evidence IDs" in script


def test_knowledge_v2_image_evidence_is_bound_to_the_original_ocr_sha_across_replay_and_rollback():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    visual = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    helper = repository.split("private static bool HasCurrentImageEvidence", 1)[1].split(
        "private static bool IsLatestImageEvidenceWithdrawal", 1
    )[0]
    resolver = helper.split("private static string ResolveImageEvidenceSha256", 1)[1].split(
        "private static bool IsSha256Evidence", 1
    )[0]
    assert "ResolveImageEvidenceSha256(state, knowledgeId, imageRef)" in helper
    assert "expectedImageSha256" in helper
    assert "IsSha256Evidence(expectedSha)" in helper
    assert "where KnowledgeId = ? order by CreatedAtTicks desc, Id desc" in resolver
    assert '"image-message-ref:" + imageMessageRef.Trim()' in resolver
    assert '"image-sha256:"' in resolver
    assert "return sha.ToLowerInvariant();" in resolver
    assert "observation.OcrImageSha256, expectedImageSha256" in visual
    assert "StringComparison.OrdinalIgnoreCase" in visual

    direct = repository.split(
        "public static bool TrySaveReviewedDirectAnswer(string seller, string question,\n"
        "            string answer, string sourceMessageId, out string result, out string savedKnowledgeId)",
        1,
    )[1].split("Atomically scopes an applied human-evidence correction", 1)[0]
    locked = direct.split("lock (state.Sync)", 1)[1].split(
        "state.Db.SaveRecordsInTransaction(writes)", 1
    )[0]
    assert "HasCurrentImageEvidence(state, shop.ShopKey, seller, record.Id" in locked

    rollback = repository.split("public static bool TryRollbackLastBotCorrection", 1)[1].split(
        "private static bool HasCurrentImageEvidence", 1
    )[0]
    assert "HasCurrentImageEvidence(state, shop.ShopKey, seller, restored.Id" in rollback
    withdrawal = repository.split("internal static int DisableKnowledgeByWithdrawnImageEvidence", 1)[1].split(
        "internal static bool TrySetEditorRecordsEnabled", 1
    )[0]
    assert 'Action = "image_evidence_withdrawn"' in withdrawal


def test_atomic_merge_history_reconstruction_is_exercised_from_two_real_sqlite_devices():
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    helper = cloud.split("internal static KnowledgeEngineV2Repository.AtomicMergeProof TryBuildIndependentAtomicMergeFromHistory(", 1)[1].split(
        "private static KnowledgeEngineV2Repository.AtomicMergeProof PersistAtomicMergeProof", 1
    )[0]
    production = cloud.split("private static KnowledgeEngineV2Repository.AtomicMergeProof FindIndependentAtomicMerge(", 1)[1].split(
        "internal static KnowledgeEngineV2Repository.AtomicMergeProof TryBuildIndependentAtomicMergeFromHistory", 1
    )[0]
    harness = read("tests/windows/test-knowledge-v2-sqlite-recovery.ps1")
    assert "GetAtomicEditRevisions(seller, local.Id)" in production
    assert "TryBuildIndependentAtomicMergeFromHistory(" in production
    assert "revisionRows" in helper
    assert "atomic-fact:" in helper
    assert "atomic-merge:" in helper
    assert "TryBuildAtomicChainMerge(l[0].Before, l, r)" in helper
    assert "atomic-device-a.db" in harness
    assert "atomic-device-b.db" in harness
    assert "Second-generation SQLite merge uses the persisted composite baseline" in harness
    assert "Same-fact conflicting SQLite edits remain unresolved" in harness
    assert "Committed SQLite delete revision blocks stale active snapshot resurrection" in harness


def test_delete_wins_merge_only_keeps_changed_remote_answer_as_candidate():
    source = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    merge = source.split("private static List<KnowledgeV2Record> MergeCloudAndLocalWithProof(", 1)[1].split(
        "private static HashSet<string> DeletedEvidenceKeys", 1
    )[0]
    helper = source.split("private static bool SameRecordContentIgnoringLifecycle(", 1)[1].split(
        "private static bool SameRecordContent(", 1
    )[0]
    assert "if (!SameRecordContentIgnoringLifecycle(cloud, local))" in merge
    assert "normalizedLeft.Enabled = right.Enabled;" in helper
    assert "normalizedLeft.Status = right.Status;" in helper
    assert "return SameRecordContent(normalizedLeft, right);" in helper
    harness = read("tests/windows/test-knowledge-v2-sqlite-recovery.ps1")
    assert "unchanged stale cloud snapshot must not create a duplicate candidate" in harness
    assert "Concurrent cloud answer is preserved only as a disabled review candidate" in harness



def test_atomic_merge_history_supports_bounded_longer_revision_branches():
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    chain = cloud.split("private static KnowledgeV2Record TryBuildAtomicChainMerge(", 1)[1].split(
        "private static AtomicEditStep ChooseEquivalentAtomicStep", 1
    )[0]
    trace = cloud.split("Func<KnowledgeV2Record,List<AtomicEditStep>> trace", 1)[1].split(
        "var l = trace(cloud)", 1
    )[0]

    assert "left.Count + right.Count > 64" in chain
    assert "chain.Count >= 32" in trace
    assert "chain.Count >= 16" not in trace
    assert "left.Count + right.Count > 32" not in chain
    assert "sourceIds.Count > 64" in cloud

def test_cloud_sync_slot_requires_current_state_ownership():
    from pathlib import Path
    source = (Path(__file__).resolve().parents[1] / "src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs").read_text(encoding="utf-8-sig")
    acquire = source.split("private static bool TryAcquireState", 1)[1].split("private static void EvictStateForShop", 1)[0]
    assert "States.TryGetValue(shopKey, out current)" in acquire
    assert "!ReferenceEquals(current, state)" in acquire
    assert "CloudSyncSlots.Release();" in acquire
    remove = source.split("private static void TryRemoveEvictedState", 1)[1].split("private static void RemoveStateIfCurrent", 1)[0]
    assert "Interlocked.Exchange(ref state.EvictWhenIdle, 0)" not in remove


def test_retired_corpus_sync_does_not_replay_or_checkpoint_a_late_response():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    ownership = service.split("private static bool KeepCurrentCorpusSyncState", 1)[1].split(
        "private static async Task SyncOnce", 1
    )[0]
    assert "Volatile.Read(ref state.EvictWhenIdle) == 0" in ownership
    assert "Volatile.Read(ref state.Syncing) == 1" in ownership
    assert "States.TryGetValue(shopKey, out current) && ReferenceEquals(current, state)" in ownership
    assert 'state.LastStatus = "sync_state_retired"' in ownership
    sync = service.split("private static async Task SyncOnce", 1)[1].split("private static bool ValidTransportDigest", 1)[0]
    stop = "if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;"
    page = sync.index("var root=await TryPagedSync")
    fallback = sync.index("if(root==null)", page)
    legacy = sync.index("root=JObject.Parse(body);", fallback)
    parse = sync.index('var revisionToken=root["revision"];', legacy)
    assert page < sync.index(stop, page) < fallback
    assert legacy < sync.index(stop, legacy) < parse
    for mutation in (
        "if (!KnowledgeEngineV2Repository.TryReplaceAllIfUnchanged(",
        "if(!KnowledgeEngineV2Repository.TryReplaceAllIfUnchanged(",
        "if(!KnowledgeEngineV2Repository.TryReplaceAllWithAtomicMergeProofs(",
        "PersistState(shop, state, cloudRevision",
        "PersistState(shop,state,0,string.Empty)",
        "PersistState(shop,state,cloudRevision,cloudFingerprint",
        "PersistState(shop,state,cloudRevision,localFingerprint",
    ):
        before = sync[:sync.index(mutation)].rstrip()
        assert before.endswith(stop), mutation


def test_retirement_stops_paged_upload_before_each_actual_write_or_auth_retry():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    transport = service.split("private static async Task<JObject> SendPagedSync", 1)[1].split(
        "private static async Task<JObject> ReadPagedSnapshot", 1
    )[0]
    callback = transport.index("async requestToken =>")
    denied = transport.index("if (mayPublish != null && !mayPublish())", callback)
    cancel = transport.index("throw new OperationCanceledException", denied)
    actual_send = transport.index("http.SendAsync(request)", cancel)
    assert callback < denied < cancel < actual_send

    upload = service.split("private static async Task<JObject> TryPagedSync", 1)[1].split(
        "private static async Task SyncRevisionHistoryOnce", 1
    )[0]
    owner = upload.index("Func<bool> mayPublish = () => KeepCurrentCorpusSyncState(shop.ShopKey, state);")
    early_stop = upload.index("if (!mayPublish()) return null;", owner)
    begin = upload.index("http,begin,mayPublish:mayPublish", early_stop)
    append = upload.index("http,append,mayPublish:mayPublish", begin)
    commit = upload.index('http,envelope("commit"),mayPublish:mayPublish', append)
    abort = upload.index('http,envelope("abort")).ConfigureAwait(false)', commit)
    retired = upload.index("if (!mayPublish()) return null;", abort)
    assert owner < early_stop < begin < append < commit < abort < retired


def test_legacy_corpus_write_revalidates_owner_in_each_transport_callback():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    sync = service.split("private static async Task SyncOnce", 1)[1].split(
        "private static bool ValidTransportDigest", 1
    )[0]
    begin = sync.index("if(root==null)", sync.index("var root=await TryPagedSync"))
    callback = sync.index("async requestToken =>", begin)
    legacy_request = sync.index('"/api/runtime/v1/bot-web/knowledge-v2-sync"', callback)
    serialized = sync.index("request.Content=new StringContent", legacy_request)
    state_guard = sync.index("if (!KeepCurrentCorpusSyncState(shop.ShopKey, state))", serialized)
    deny = sync.index("throw new OperationCanceledException", state_guard)
    send = sync.index("http.SendAsync(request)", deny)
    graceful_stop = sync.index("catch (OperationCanceledException) when (!KeepCurrentCorpusSyncState", send)
    finish = sync.index('var revisionToken=root["revision"];', graceful_stop)
    assert begin < callback < legacy_request < serialized < state_guard < deny < send < graceful_stop < finish
    assert "return;" in sync[graceful_stop:finish]


def test_revision_history_checks_original_owner_before_page_and_after_body():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    assert "await SyncRevisionHistoryOnce(shop, url, token, state)" in service
    revision, feedback = service.split("private static async Task SyncRevisionHistoryOnce", 1)[1].split(
        "private static async Task SyncFeedbackOnce", 1
    )
    assert "State state)" in revision
    guard = "if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;"
    page = revision.index("for (var i = 0; i < 4; i++)")
    first = revision.index(guard, page)
    assert first < revision.index("BuildRevisionSyncRequest", page)
    body = revision.index("var contents = await response.Content.ReadAsStringAsync()")
    second = revision.index(guard, body)
    assert body < second < revision.index("ApplyRevisionSyncResponse", body)
    feedback = feedback.split("private static void TouchState", 1)[0]
    assert "await SyncFeedbackOnce(shop, url, token, state)" in service
    assert "ApplyCloudFeedbackResponse" in feedback


def test_feedback_checks_original_owner_before_page_and_after_body():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    guard = "if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;"
    assert "await SyncFeedbackOnce(shop, url, token, state)" in service
    caller = service.index("await SyncFeedbackOnce(shop, url, token, state)")
    assert service.index(guard, caller) < service.index('state.FeedbackStatus = "synced";', caller)
    feedback = service.split("private static async Task SyncFeedbackOnce", 1)[1].split(
        "private static void TouchState", 1
    )[0]
    assert "State state)" in feedback
    loop = feedback.index("for (var i = 0; i < 4; i++)")
    assert feedback.index(guard, loop) < feedback.index("BuildCloudFeedbackRequest", loop)
    body = feedback.index("var contents = await response.Content.ReadAsStringAsync()")
    assert body < feedback.index(guard, body) < feedback.index("ApplyCloudFeedbackResponse", body)


def test_strategy_sync_failures_are_exposed_in_read_only_cloud_diagnostics():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    assert 'public string StrategySyncStatus = "not_started";' in service
    assert 'state.StrategySyncStatus = strategyStatus;' in service
    assert 'state.StrategySyncStatus = "failed";' in service
    assert 'state.StrategySyncStatus = "conflict";' in service
    assert '["strategySyncStatus"]=state.StrategySyncStatus' in service
    assert 'knowledge-v2-sync-snapshot.json' in service
    assert 'StrategySyncStatus = "failed: "' not in service


def test_strategy_sync_reports_pending_until_repository_confirms_no_more_work():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    sync = service.split("private static async Task<string> SyncStrategyHistoryOnce", 1)[1].split(
        "private static async Task SyncFeedbackOnce", 1
    )[0]
    budget = sync.index("for (var i = 0; i < 4; i++)")
    applied = sync.index("if (!KnowledgeEngineV2Repository.ApplyStrategySyncResponse", budget)
    assert sync.index('return "synced";', applied) < sync.index('return "pending";', applied)
    assert 'HttpStatusCode.Conflict' in sync
    assert 'return "conflict";' in sync
    assert 'errorBody' not in sync
    assert 'Safe(' not in sync


def test_strategy_sync_rechecks_owner_before_transport_and_replay():
    service = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    sync = service.split("private static async Task<string> SyncStrategyHistoryOnce", 1)[1].split(
        "private static async Task SyncFeedbackOnce", 1
    )[0]
    callback = sync.index("async requestToken =>")
    guard = "if (!KeepCurrentCorpusSyncState(shop.ShopKey, state))"
    send = sync.index("http.SendAsync(request)", callback)
    assert callback < sync.index(guard, callback) < send
    assert sync.index("throw new OperationCanceledException", callback) < send
    body = sync.index("var contents = await response.Content.ReadAsStringAsync()")
    assert body < sync.index(guard, body) < sync.index("ApplyStrategySyncResponse", body)


def test_strategy_sync_conflict_is_typed_and_status_is_current_shop_read_only():
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert 'throw new StrategySyncConflictException("同一策略历史ID内容冲突");' in repository
    assert 'throw new StrategySyncConflictException("两个设备修改了同一策略版本，需先解决版本冲突");' in repository
    assert 'catch (KnowledgeEngineV2Repository.StrategySyncConflictException)' in cloud
    status = cloud.split("internal static string GetStrategySyncStatus", 1)[1].split(
        "internal static void SetEnabledForShop", 1
    )[0]
    assert "IsEnabledForShop(shop)" in status
    assert "States.TryGetValue(shop.ShopKey, out state)" in status
    assert "lock (state.SyncRoot)" in status
    assert "ReferenceEquals(current, state)" in status
    assert "return state.StrategySyncStatus;" in status
    assert "QueueSync(" not in status
    assert "GetStrategySyncStatus(RequireShop())" in ui
    assert 'case "conflict":' in ui
    assert 'case "pending":' in ui
    assert '"KnowledgeV2.Strategy.SyncStatus"' in ui
    assert '"KnowledgeV2.Strategy.RefreshSyncStatus"' in ui
