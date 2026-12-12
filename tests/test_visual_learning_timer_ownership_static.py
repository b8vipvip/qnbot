from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_replaced_visual_learning_timer_cannot_consume_its_successor():
    source = (ROOT / "src/Bot/ChromeNs/VisualKnowledgeLearningService.cs").read_text(encoding="utf-8-sig")
    schedule = source.split("private static void Schedule(", 1)[1].split(
        "private static void RunObservationTimer(", 1
    )[0]
    assert schedule.index("Timeout.Infinite, Timeout.Infinite") < schedule.index("lock (TimerScheduleSync)")
    assert schedule.index("Timers[id] = scheduled;") < schedule.index("scheduled.Change(")
    assert "Task.Run(() => RunObservationTimer(id, scheduled))" in schedule
    callback = source.split("private static void RunObservationTimer(", 1)[1].split(
        "private static void DisposeObservationTimer(", 1
    )[0]
    claim = "if (!current.Remove(new KeyValuePair<string, Timer>(id, scheduled))) return;"
    assert callback.index(claim) < callback.index("DisposeObservationTimer(scheduled);")
    assert callback.index(claim) < callback.index("FinalizeObservation(id);")
    assert "lock (TimerScheduleSync) Timers.TryRemove(observationId, out timer);" in source
