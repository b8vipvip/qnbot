"""Exercise receipt and retry-budget decisions without repository mutations."""
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / ".github"))
from gptauto.engine import gate
from gptauto.executor import next_action
from gptauto.model import Gate, GateStatus, GateStep, State, Task
from gptauto.orchestrator import canonicalize_task


def _task():
    return Task(
        "budget", "test the local retry budget", "fixture/repo", [],
        state=State.EXECUTE,
        plan=[GateStep(Gate.PR_CI)],
        max_repair_attempts=1,
        metadata={"current_pr_head_sha": "current", "event_head_sha": "current",
                  "workflow_conclusion": "failure"},
    )


def _exhausted_task():
    task = _task()
    gate(task, Gate.PR_CI, GateStatus.FAILED, "first failure")
    gate(task, Gate.PR_CI, GateStatus.FAILED, "failure after the allowed retry")
    assert task.state == State.BLOCKED
    return task


def test_retry_budget_boundary_survives_round_trip():
    task = _task()
    gate(task, Gate.PR_CI, GateStatus.FAILED, "first failure")
    assert next_action(task)["action"] == "repair_request"
    gate(task, Gate.PR_CI, GateStatus.FAILED, "failure after the allowed retry")
    task = Task.from_dict(task.to_dict())

    generation = task.metadata["generation"]
    for _ in range(2):
        result = next_action(task)
        assert result["action"] == "user_action_required"
        assert result["blocked_reason"] == "repair_budget_exhausted"
        assert result["completion_lease"]["host_control"]["generation"] == generation
        assert not result["completion_lease"]["host_control"]["terminal_done"]
    assert task.state == State.BLOCKED
    assert task.repair_attempts == 2


def test_stale_failure_cannot_supersede_an_exhausted_budget():
    task = _exhausted_task()
    task.metadata["event_head_sha"] = "older"
    result = next_action(task)
    assert result["action"] == "user_action_required"
    assert result["blocked_reason"] == "repair_budget_exhausted"


def test_existing_reconciler_receipt_remains_terminal():
    task = _exhausted_task()
    task.metadata.update(
        merge_sha="verified", terminal_done_provenance="reconciler",
        terminal_done_merge_sha="verified", terminal_done_pr_ci_run_id="1",
    )
    assert canonicalize_task(task)["terminal_done"]
    assert next_action(task)["action"] == "done"


def test_explicit_budget_increase_does_not_mask_a_workflow_approval():
    task = _exhausted_task()
    assert next_action(task)["blocked_reason"] == "repair_budget_exhausted"
    task.max_repair_attempts = 3
    task.metadata["workflow_conclusion"] = "action_required"

    result = next_action(task)
    assert result["action"] == "user_action_required"
    assert result["blocked_reason"] == "workflow_approval_required"


def test_runner_yields_after_charging_a_single_observed_ci_failure():
    from gptauto.github import GitHubClient, RunSummary
    from gptauto.orchestrator import Orchestrator
    from gptauto.runner import run_until_wait

    class UnchangedCI:
        classify_run = staticmethod(GitHubClient.classify_run)

        def __init__(self):
            self.reads = 0

        def latest_run(self, **_filters):
            self.reads += 1
            assert self.reads <= 3, "poller failed to yield to its caller"
            return RunSummary("completed", "failure", 501)

    task = _task()
    task.metadata["work_branch"] = "fixture"
    client = UnchangedCI()
    assert run_until_wait(task, Orchestrator(client), poll_seconds=0) is task
    assert client.reads == 1
    assert task.repair_attempts == 1
    assert task.state == State.EXECUTE
    assert next_action(task)["action"] == "repair_request"


def test_bugfix_prefixed_release_word_does_not_trigger_release():
    from gptauto.observer import release_expected

    assert not release_expected("fix: release notes update")
    assert not release_expected("docs: publish build log")
    assert release_expected("publish v1.2.3")
