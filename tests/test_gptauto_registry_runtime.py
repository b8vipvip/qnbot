"""Offline process-level checks for GPTAuto's local task index."""
import json
import multiprocessing
from pathlib import Path
import sys

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / ".github"))
from gptauto import registry
from gptauto.model import Task


def _writer(root, writer, ready):
    ready.wait(20)
    for sequence in range(12):
        task_id = f"{writer}-{sequence}"
        task = Task(task_id, "registry fixture", "fixture/repo", [])
        registry.register(task, root, branch=f"fixture/{task_id}")


def test_registry_preserves_all_cross_process_updates(tmp_path):
    context = multiprocessing.get_context("spawn")
    count = 8
    ready = context.Barrier(count)
    workers = [
        context.Process(target=_writer, args=(tmp_path, i, ready))
        for i in range(count)
    ]
    try:
        for worker in workers:
            worker.start()
        for worker in workers:
            worker.join(45)
        assert [worker.exitcode for worker in workers] == [0] * count

        data = json.loads(registry.registry_path(tmp_path).read_text(encoding="utf-8"))
        expected = {f"{i}-{n}" for i in range(count) for n in range(12)}
        assert set(data["tasks"]) == expected
        assert all(row["branch"] == f"fixture/{tid}" for tid, row in data["tasks"].items())
        assert registry.latest(tmp_path) == data["tasks"][data["latest_task_id"]]
    finally:
        for worker in workers:
            if worker.is_alive():
                worker.kill()
            if worker.pid is not None:
                worker.join()


def test_registry_unlocks_after_corrupt_index_without_overwriting_it(tmp_path):
    path = registry.registry_path(tmp_path)
    path.parent.mkdir()
    path.write_bytes(b'{"tasks": null}')
    task = Task("retry", "registry fixture", "fixture/repo", [])

    with pytest.raises(ValueError, match="Invalid GPTAuto task registry"):
        registry.register(task, tmp_path)
    assert path.read_bytes() == b'{"tasks": null}'

    path.unlink()
    registry.register(task, tmp_path)
    assert registry.latest(tmp_path)["task_id"] == "retry"
