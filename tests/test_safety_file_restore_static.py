from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_safety_file_rejects_partial_candidate_before_copying_it_into_place():
    source = (ROOT / "src/BotLib/FileSerializer/SafetyFile.cs").read_text(encoding="utf-8-sig")
    fallback = source.split("private static bool TryRestoreFile(string fn)", 1)[1].split(
        "private static bool RestoreFromFileOldSize", 1
    )[0]
    assert fallback.index("RestoreFromFileNewSize(fn)") < fallback.index("RestoreFromFileOldSize(fn)")
    restore = source.split("private static bool RestoreFromFileWithSize(", 1)[1].split(
        "private static string GetFilenameStartWith", 1
    )[0]
    assert restore.index("AssertFileSize(startWithFn);") < restore.index("File.Copy(startWithFn, fn);")
    assert "catch" in restore and "return false;" in restore.split("catch", 1)[1]
    validate = source.split("private static void AssertFileSize(", 1)[1].split(
        "private static void WriteStreamToFile", 1
    )[0]
    assert "Trace.Assert" not in validate
    assert "if (fileSizeFromFilename != fileInfo.Length)" in validate
    assert "throw new InvalidDataException(" in validate
