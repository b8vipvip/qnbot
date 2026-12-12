from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_delayed_delegate_releases_one_shot_retention_on_failure():
    source = (ROOT / "src/BotLib/Misc/DelayCaller.cs").read_text(encoding="utf-8-sig")
    one_shot = source.split("dc = new DelayCaller", 1)[1].split("_set.TryAdd", 1)[0]
    assert one_shot.index("try") < one_shot.index("act();") < one_shot.index("finally")
    assert one_shot.index("finally") < one_shot.index("_set.xTryRemove(dc);")


def test_delayed_timer_logs_failure_and_only_retires_the_completed_schedule():
    source = (ROOT / "src/BotLib/Misc/DelayCaller.cs").read_text(encoding="utf-8-sig")
    schedule, callback = source.split("private void Callback", 1)
    assert schedule.index("++_scheduleVersion;") < schedule.index("new Timer(")
    assert callback.index("scheduleVersion = _scheduleVersion;") < callback.index("_act();")
    assert callback.index("_act();") < callback.index("Log.Exception(ex);") < callback.index("finally")
    cleanup = callback.split("finally", 1)[1]
    assert cleanup.index("lock (_synobj)") < cleanup.index("if (scheduleVersion == _scheduleVersion)")
    assert cleanup.index("if (scheduleVersion == _scheduleVersion)") < cleanup.index("_timer.Dispose();")
    assert cleanup.index("_timer.Dispose();") < cleanup.index("_timer = null;") < cleanup.index("_isBusy = false;")
