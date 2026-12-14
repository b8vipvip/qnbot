from dataclasses import dataclass
from .engine import gate
from .github import GitHubClient
from .model import CriterionStatus, Gate, GateStatus, State, Task


REPAIR_BUDGET_EXHAUSTED = "repair_budget_exhausted"


@dataclass(frozen=True)
class Decision:
    action: str
    reason: str


def _step(task: Task, gate_name: Gate):
    return next((s for s in task.plan if s.gate == gate_name), None)


def canonical_phase(task: Task) -> str:
    """Protocol v2 single lifecycle authority derived only from durable task evidence."""
    conclusion = str(task.metadata.get("workflow_conclusion") or "").lower()
    pr_ci_status = str(task.metadata.get("pr_ci_status") or "").lower()
    pr_ci_conclusion = str(task.metadata.get("pr_ci_conclusion") or "").lower()
    event_head = str(task.metadata.get("event_head_sha") or "")
    current_head = str(task.metadata.get("current_pr_head_sha") or task.metadata.get("head_sha") or "")
    current_event = not (event_head and current_head and event_head != current_head)
    merge_sha = str(task.metadata.get("merge_sha") or "")
    raw_terminal_evidence_version = task.metadata.get("terminal_done_evidence_version")
    try:
        terminal_evidence_version = (
            1 if raw_terminal_evidence_version in (None, "") else int(raw_terminal_evidence_version)
        )
    except (TypeError, ValueError):
        # Malformed version metadata is not legacy evidence; require the strict v2 fields.
        terminal_evidence_version = 2
    if terminal_evidence_version < 1:
        terminal_evidence_version = 2
    versioned_terminal_evidence_complete = (
        terminal_evidence_version < 2
        or (
            bool(str(task.metadata.get("terminal_done_main_ci_run_id") or "").strip())
            and bool(str(task.metadata.get("terminal_done_reconcile_run_id") or "").strip())
            and task.metadata.get("terminal_done_release_required") is not None
            and (
                not bool(task.metadata.get("terminal_done_release_required"))
                or (
                    task.metadata.get("terminal_done_release_published") is True
                    and bool(str(task.metadata.get("terminal_done_release_run_id") or "").strip())
                    and bool(str(task.metadata.get("terminal_done_release_id") or "").strip())
                    and bool(str(task.metadata.get("terminal_done_release_tag") or "").strip())
                )
            )
        )
    )
    terminal_reconciled = (
        bool(merge_sha)
        and str(task.metadata.get("terminal_done_provenance") or "") == "reconciler"
        and str(task.metadata.get("terminal_done_merge_sha") or "") == merge_sha
        and bool(str(task.metadata.get("terminal_done_pr_ci_run_id") or "").strip())
        and versioned_terminal_evidence_complete
    )
    # A successful Reconcile receipt is immutable for this exact merge SHA.
    # Later Observer events may add evidence, but cannot reopen or bypass it.
    if terminal_reconciled:
        return "DONE"

    # Keep the engine's persisted budget stop ahead of failed gate evidence.
    # A verified terminal receipt still wins above, without requesting a retry.
    if task.repair_attempts > task.max_repair_attempts:
        return "USER_ACTION_REQUIRED"

    # GitHub uses action_required for an approval/actor intervention gate. It is
    # not product-code failure evidence and must never spend a repair generation.
    if current_event and (conclusion == "action_required" or pr_ci_conclusion == "action_required"):
        return "USER_ACTION_REQUIRED"

    failed = next(
        (s for s in task.plan if s.required and s.status == GateStatus.FAILED),
        None,
    )
    current_failure = conclusion in {"failure", "timed_out", "startup_failure"} and current_event
    current_pr_ci_failure = (
        current_event
        and pr_ci_status == "completed"
        and pr_ci_conclusion in {"failure", "timed_out", "startup_failure"}
    )
    if failed or current_failure or current_pr_ci_failure:
        return "REPAIR_REQUIRED"

    # Explicit maintainer/user gates take precedence over a pending merge gate.
    if task.state == State.BLOCKED:
        return "USER_ACTION_REQUIRED"

    merge = _step(task, Gate.MERGE)
    main_ci = _step(task, Gate.MAIN_CI)
    release = _step(task, Gate.RELEASE)
    if merge and merge.required and merge.status not in {GateStatus.PASSED, GateStatus.SKIPPED}:
        pr_ci = _step(task, Gate.PR_CI)
        if pr_ci and pr_ci.status in {GateStatus.WAITING, GateStatus.PENDING}:
            return "PR_CI"
        return "MERGE"
    pr_ci = _step(task, Gate.PR_CI)
    if pr_ci and pr_ci.required and (
        pr_ci.status != GateStatus.PASSED
        or not str(task.metadata.get("pr_ci_run_id") or "").strip()
    ):
        return "PR_CI"
    if main_ci and main_ci.required and main_ci.status not in {GateStatus.PASSED, GateStatus.SKIPPED}:
        return "POST_MERGE_CI"
    if bool(task.metadata.get("release_required")):
        if not release or release.status not in {GateStatus.PASSED, GateStatus.SKIPPED}:
            return "RELEASE_VERIFY" if task.metadata.get("release_run_id") else "RELEASE"
    # A merged PR is not terminal merely because Observer can see green CI and a
    # published tag. Reconcile must capture exact-SHA terminal evidence itself.
    if str(task.metadata.get("pr_number") or "").strip() and merge_sha:
        return "RECONCILE"
    if task.required_gates_satisfied() and task.criteria_satisfied():
        return "DONE"
    if task.state == State.BLOCKED:
        return "USER_ACTION_REQUIRED"
    return "RUNNING" if task.state != State.VERIFY else "WAITING_GITHUB"


def canonicalize_task(task: Task) -> dict:
    """Project evidence into the one canonical task/host lifecycle state."""
    phase = canonical_phase(task)
    previous = str(task.metadata.get("phase") or "")
    if phase == "DONE":
        task.state = State.DONE
    elif phase == "REPAIR_REQUIRED":
        task.state = State.EXECUTE
    elif phase in {"PR_CI", "POST_MERGE_CI", "RELEASE", "RELEASE_VERIFY", "WAITING_GITHUB", "RECONCILE"}:
        task.state = State.VERIFY
    elif phase == "USER_ACTION_REQUIRED":
        task.state = State.BLOCKED
    elif task.state == State.DONE:
        task.state = State.VERIFY

    generation = int(task.metadata.get("generation") or 0)
    if phase == "REPAIR_REQUIRED" and previous != "REPAIR_REQUIRED":
        generation += 1
    task.metadata["phase"] = phase
    task.metadata["generation"] = generation
    task.metadata["repair_owner"] = "repair_pipeline" if phase == "REPAIR_REQUIRED" else ""
    terminal = phase == "DONE"
    blocked = phase == "USER_ACTION_REQUIRED"
    task.metadata["terminal_done"] = terminal
    task.metadata["allow_foreground_exit"] = terminal or blocked
    task.metadata["completion_lease"] = "DONE" if terminal else "BLOCKED" if blocked else "ACTIVE"
    task.metadata["protocol"] = "gptauto.task-state/v2"
    task.metadata["continuation_required"] = phase == "REPAIR_REQUIRED"
    budget_exhausted = task.repair_attempts > task.max_repair_attempts
    if not budget_exhausted and task.metadata.get("blocked_reason") == REPAIR_BUDGET_EXHAUSTED:
        task.metadata.pop("blocked_reason")
    if blocked:
        if budget_exhausted:
            task.metadata["blocked_reason"] = REPAIR_BUDGET_EXHAUSTED
        else:
            task.metadata.setdefault("blocked_reason", "workflow_approval_required")
    current_head = str(task.metadata.get("current_pr_head_sha") or task.metadata.get("head_sha") or "")
    task.metadata["continuation_key"] = f"{task.task_id}:{generation}:{current_head or 'no-head'}"
    if previous != phase:
        task.record(
            f"canonical lifecycle transition {previous or '-'} -> {phase}",
            kind="lifecycle",
            evidence=f"generation={generation}",
        )
    return {
        "phase": phase,
        "generation": generation,
        "repair_owner": str(task.metadata.get("repair_owner") or ""),
        "terminal_done": terminal,
        "allow_foreground_exit": terminal or blocked,
        "completion_lease": "DONE" if terminal else "BLOCKED" if blocked else "ACTIVE",
        "protocol": "gptauto.task-state/v2",
        "continuation_required": phase == "REPAIR_REQUIRED",
        "continuation_key": str(task.metadata.get("continuation_key") or ""),
        "blocked_reason": str(task.metadata.get("blocked_reason") or "") if blocked else "",
    }


class Orchestrator:
    def __init__(self, client: GitHubClient):
        self.github = client

    def decide_gate(self, task, step):
        m = task.metadata
        g = step.gate
        if g == Gate.PR:
            return Decision("passed", f"PR #{m['pr_number']} recorded") if m.get("pr_number") else Decision("wait", "PR not recorded")
        if g == Gate.PR_CI:
            branch = m.get("work_branch")
            if not branch:
                return Decision("blocked", "work_branch is required")
            r = self.github.latest_run(branch=branch, event="pull_request", workflow=m.get("ci_workflow"), head_sha=m.get("work_head_sha"))
            c = self.github.classify_run(r)
            return Decision("wait" if c in {"waiting", "missing"} else c, f"PR CI run {r.run_id} is {c}")
        if g == Gate.MERGE:
            n = m.get("pr_number")
            if not n:
                return Decision("blocked", "pr_number is required")
            return Decision("passed", f"PR #{n} merged") if self.github.pull(int(n)).get("merged") else Decision("wait", f"PR #{n} not merged")
        if g == Gate.MAIN_CI:
            r = self.github.latest_run(branch=m.get("default_branch", "main"), event="push", workflow=m.get("ci_workflow"), head_sha=m.get("merge_sha"))
            c = self.github.classify_run(r)
            return Decision("wait" if c in {"waiting", "missing"} else c, f"main CI run {r.run_id} is {c}")
        if g == Gate.RELEASE:
            tag = m.get("release_tag")
            if not tag:
                return Decision("blocked", "release_tag is required")
            rel = self.github.release_by_tag(tag)
            return Decision("passed", f"release {tag} exists") if rel and not rel.get("draft") else Decision("wait", f"release {tag} missing")
        if g == Gate.RUNTIME_VERIFY:
            v = m.get("verification", {})
            if v.get("passed") is True:
                return Decision("passed", v.get("reason", "final verification passed"))
            if v.get("passed") is False:
                return Decision("failed", v.get("reason", "final verification failed"))
            return Decision("wait", "final verification evidence not recorded")
        return Decision("worker", f"{g.value} requires host/reasoning action")

    def reconcile_once(self, task):
        canonicalize_task(task)
        if task.state != State.EXECUTE:
            return Decision("wait", f"{task.state.value} is not an execution state")
        step = next((x for x in task.plan if x.required and x.status not in {GateStatus.PASSED, GateStatus.SKIPPED}), None)
        if not step:
            return Decision("ready", "all required gates satisfied")
        d = self.decide_gate(task, step)
        if d.action == "passed":
            gate(task, step.gate, GateStatus.PASSED, d.reason)
        elif d.action == "failed":
            gate(task, step.gate, GateStatus.FAILED, d.reason)
        elif d.action == "blocked":
            task.state = State.BLOCKED
            task.record(d.reason)
        elif d.action == "wait":
            step.status = GateStatus.WAITING
        canonicalize_task(task)
        return d
