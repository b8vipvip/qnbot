from pathlib import Path

SOURCE = Path(__file__).resolve().parents[1] / "src/BotLib/Db/Sqlite/PersistentParams.cs"


def test_parameter_cache_is_only_updated_after_the_database_save():
    source = SOURCE.read_text(encoding="utf-8-sig")
    save = source.split("public static void TrySaveParam(string key, string value)", 1)[1]
    save = save.split("public static void TrySaveParam<T>", 1)[0]
    assert save.index("lock (WriteSync)") < save.index("_cache.TryGetValue(")
    assert save.index("_db.SaveOneRecord(") < save.index("_cache[key] = value;")


def test_prefix_reset_serializes_with_saves_and_evicts_only_committed_rows():
    source = SOURCE.read_text(encoding="utf-8-sig")
    reset = source.split("private static void DeleteParamsForKeyBeginWith", 1)[1]
    reset = reset.split("public static List<string> GetKeysOf2KeyParamsByMasterKey", 1)[0]
    assert reset.index("lock (WriteSync)") < reset.index("_db.ReadRecords<ParamItem>(")
    assert reset.index("_db.DeleteInTransaction(") < reset.index("_cache.TryRemove(row.Key")
    assert "_cache.Clear(" not in reset and "ClearCache(" not in reset
    assert "_cache.ContainsKey(" not in source
