import json
import os
from pathlib import Path
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
WORKER = """
import argparse, json, os, sys, time
from pathlib import Path
from gptauto import cli
from gptauto.model import Task
from contextlib import contextmanager
who, work=sys.argv[1:]
work=Path(work); original=Task.load
def wait_for(p):
    deadline=time.monotonic()+8
    while not p.exists():
        if time.monotonic()>deadline: raise RuntimeError(p)
        time.sleep(.01)
def load(cls,p):
    task=original(p)
    (work/(who+'-loaded')).touch()
    if who=='A':
        wait_for(work/('B-lock' if hasattr(cli, '_registry_write_lock') else 'B-finished'))
    return task
Task.load=classmethod(load)
if hasattr(cli, '_registry_write_lock'):
    original_lock=cli._registry_write_lock
    @contextmanager
    def lock(path):
        (work/(who+'-lock')).touch()
        with original_lock(path): yield
    cli._registry_write_lock=lock
sys.argv=['gptauto','--log-root',str(work/'logs'),'--registry-root',str(work/'registry'),'bind',str(work/'task.json'),*(['--branch','synthetic'] if who=='A' else ['--pr-number','7'])]
result=cli.main()
(work/(who+'-finished')).touch()
raise SystemExit(result)
"""


def test_cli_concurrent_binds_preserve_both_refs(tmp_path):
    wd = tmp_path
    env = {**os.environ, "PYTHONPATH": str(ROOT / ".github"), "PYTHONDONTWRITEBYTECODE": "1"}
    props = ["--log-root", str(wd / "logs"), "--registry-root", str(wd / "registry")]
    subprocess.run([sys.executable, "-B", "-m", "gptauto.cli", *props, "init",
                    "--goal", "fixture", "--repo", "fixture/repo", "--out", str(wd / "task.json")],
                   env=env, check=True, capture_output=True, timeout=10)
    procs = []
    def launch(who):
        proc = subprocess.Popen([sys.executable, "-B", "-c", WORKER, who, str(wd)], env=env)
        procs.append(proc)
        return proc
    try:
        a = launch("A")
        deadline = time.monotonic() + 8
        while not (wd / "A-loaded").exists():
            assert a.poll() is None and time.monotonic() < deadline
            time.sleep(.01)
        b = launch("B")
        assert a.wait(10) == b.wait(10) == 0
    finally:
        for proc in procs:
            if proc.poll() is None:
                proc.kill()
                proc.wait()
    task = json.loads((wd / "task.json").read_text(encoding="utf-8"))
    item = json.loads((wd / "registry/tasks/index.json").read_text(encoding="utf-8"))["tasks"][task["task_id"]]
    assert task["metadata"]["branch"] == item["branch"] == "synthetic"
    assert task["metadata"]["pr_number"] == item["pr_number"] == "7"


def test_cli_status_does_not_create_lock_and_init_rejects_registry_paths(tmp_path):
    env = {**os.environ, "PYTHONPATH": str(ROOT / ".github"), "PYTHONDONTWRITEBYTECODE": "1"}
    args = [sys.executable, "-B", "-m", "gptauto.cli", "--log-root", str(tmp_path / "logs"),
            "--registry-root", str(tmp_path / "registry")]
    init = args + ["init", "--goal", "fixture", "--repo", "fixture/repo", "--out"]
    task_path = tmp_path / "task.json"
    subprocess.run(init + [str(task_path)], env=env, check=True, capture_output=True, timeout=10)
    # A copied task fixture has no sidecar; status must not create one.
    snapshot = tmp_path / "snapshot.json"
    snapshot.write_bytes(task_path.read_bytes())
    checked = subprocess.run(args + ["status", str(snapshot)], env=env, check=True,
                             capture_output=True, timeout=10)
    assert json.loads(checked.stdout)["task_id"] == json.loads(snapshot.read_bytes())["task_id"]
    assert not snapshot.with_suffix(".json.lock").exists()

    index = tmp_path / "registry/tasks/index.json"
    original = index.read_bytes()
    for reserved in (index, index.with_suffix(".json.lock")):
        failed = subprocess.run(init + [str(reserved)], env=env, capture_output=True, timeout=10)
        assert failed.returncode != 0
        assert b"Task file must not be the registry index or its lock file" in failed.stderr
        assert index.read_bytes() == original


def test_verify_rejects_out_of_range_criterion_without_writing_task(tmp_path):
    env = {**os.environ, "PYTHONPATH": str(ROOT / ".github"), "PYTHONDONTWRITEBYTECODE": "1"}
    args = [sys.executable, "-B", "-m", "gptauto.cli", "--log-root", str(tmp_path / "logs"),
            "--registry-root", str(tmp_path / "registry")]
    task = tmp_path / "task.json"

    def call(*parts):
        return subprocess.run(args + list(parts), env=env, capture_output=True, timeout=10)

    assert call("init", "--goal", "fixture", "--repo", "fixture/repo", "--gate", "PR_CI",
                "--done", "first", "--done", "second", "--out", str(task)).returncode == 0
    assert call("gate", str(task), "PR_CI", "passed", "--evidence", "fixture").returncode == 0
    original = task.read_bytes()
    for index in ("-1", "2"):
        invalid = call("verify", str(task), index, "passed", "--evidence", "fixture")
        assert invalid.returncode != 0
        assert b"criterion index out of range" in invalid.stderr
        assert task.read_bytes() == original

    for index in ("0", "1"):
        assert call("verify", str(task), index, "passed", "--evidence", "fixture").returncode == 0
    assert call("finish", str(task)).returncode == 0
    assert json.loads(call("status", str(task)).stdout)["complete"]
