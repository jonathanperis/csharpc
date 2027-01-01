#!/usr/bin/env python3
"""Maintain a single tracking issue for scheduled GitHub Actions workflow health.

Queries the latest completed scheduled run on the default branch for every tracked
scheduled workflow, then opens/updates/reopens/closes one `ci`-labeled issue so
scheduled failures or timeout cutoffs are visible without opening the Actions tab.

Usage:
  python3 tools/scheduled-health.py [--repo OWNER/REPO] [--branch main] [--dry-run]
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
from typing import Any

ISSUE_TITLE = "Scheduled workflows health"
ISSUE_LABEL = "ci"
MARKER_PREFIX = "<!-- scheduled-workflows-health "
MARKER_RE = re.compile(r"<!-- scheduled-workflows-health (\{.*?\}) -->")

# Every workflow in .github/workflows/ with a `schedule:` trigger: (filename, workflow name).
TRACKED_WORKFLOWS: list[tuple[str, str]] = [
    ("ci.yml", "CI"),
    ("bootstrap.yml", "Bootstrap"),
    ("il-main.yml", "Program as IL"),
    ("compat.yml", "Compatibility"),
    ("bench.yml", "Benchmarks"),
    ("tls-bench.yml", "TLS benchmarks"),
    ("sockets-bench.yml", "Socket benchmarks"),
    ("techempower.yml", "TechEmpower"),
    ("gc-concurrent.yml", "GC concurrent"),
    ("nursery.yml", "GC nursery"),
    ("fuzz.yml", "Fuzz & sanitizers"),
    ("codeql.yml", "CodeQL"),
    ("real-world-apps.yml", "Real-World Apps"),
    ("release.yml", "Release"),
]

OK_RUN_CONCLUSIONS = {"success"}
OK_JOB_CONCLUSIONS = {"success", "skipped", "neutral"}
MAX_JOBS_SHOWN = 6


class GitHubClient:
    """Thin `gh api` client using subprocess argument lists (no shell interpolation)."""

    def __init__(self, repo: str, dry_run: bool = False) -> None:
        self.repo = repo
        self.dry_run = dry_run

    def _api(
        self,
        path: str,
        *,
        method: str = "GET",
        payload: dict[str, Any] | None = None,
        paginate: bool = False,
    ) -> Any:
        cmd = ["gh", "api", "-X", method]
        if paginate:
            cmd.extend(["--paginate", "--slurp"])
        cmd.append(path)
        stdin_data: str | None = None
        if payload is not None:
            cmd.extend(["--input", "-"])
            stdin_data = json.dumps(payload)
        proc = subprocess.run(
            cmd,
            input=stdin_data,
            capture_output=True,
            text=True,
            check=False,
        )
        if proc.returncode != 0:
            raise RuntimeError(
                f"gh api {method} {path} failed (exit {proc.returncode}): {proc.stderr.strip()}"
            )
        out = proc.stdout.strip()
        return json.loads(out) if out else None

    def get_latest_scheduled_run(self, wf_file: str, branch: str) -> dict[str, Any] | None:
        # Avoid GitHub's `status=completed` query filter, which can omit recently completed runs;
        # fetch the latest 10 scheduled runs and pick the newest completed one client-side.
        data = self._api(
            f"/repos/{self.repo}/actions/workflows/{wf_file}/runs"
            f"?event=schedule&branch={branch}&per_page=10"
        )
        for run in (data or {}).get("workflow_runs") or []:
            if run.get("status") == "completed":
                return run
        return None

    def get_run_jobs(self, run_id: int) -> list[dict[str, Any]]:
        pages = self._api(
            f"/repos/{self.repo}/actions/runs/{run_id}/jobs?per_page=100",
            paginate=True,
        )
        jobs: list[dict[str, Any]] = []
        for page in pages or []:
            jobs.extend(page.get("jobs") or [])
        return jobs

    def list_ci_issues(self) -> list[dict[str, Any]]:
        pages = self._api(
            f"/repos/{self.repo}/issues?state=all&labels={ISSUE_LABEL}&per_page=100",
            paginate=True,
        )
        issues: list[dict[str, Any]] = []
        for page in pages or []:
            for item in page:
                if "pull_request" not in item:
                    issues.append(item)
        return issues

    def create_issue(self, title: str, body: str, labels: list[str]) -> dict[str, Any]:
        if self.dry_run:
            return {"number": 0, "html_url": "(dry-run)"}
        return self._api(
            f"/repos/{self.repo}/issues",
            method="POST",
            payload={"title": title, "body": body, "labels": labels},
        )

    def update_issue(self, number: int, payload: dict[str, Any]) -> dict[str, Any]:
        if self.dry_run:
            return {"number": number, "html_url": "(dry-run)"}
        return self._api(
            f"/repos/{self.repo}/issues/{number}",
            method="PATCH",
            payload=payload,
        )

    def comment_issue(self, number: int, body: str) -> dict[str, Any]:
        if self.dry_run:
            return {"id": 0}
        return self._api(
            f"/repos/{self.repo}/issues/{number}/comments",
            method="POST",
            payload={"body": body},
        )


def load_event_workflow_run(event_path: str | None, branch: str) -> dict[str, Any] | None:
    """Return the triggering workflow_run payload if it is a completed scheduled run on `branch`."""
    if not event_path or not os.path.isfile(event_path):
        return None
    with open(event_path, encoding="utf-8") as f:
        event = json.load(f)
    wr = event.get("workflow_run")
    if not isinstance(wr, dict):
        return None
    if (
        wr.get("event") == "schedule"
        and wr.get("status") == "completed"
        and wr.get("head_branch") == branch
    ):
        return wr
    return None


def select_latest_run(
    api_run: dict[str, Any] | None,
    event_run: dict[str, Any] | None,
    wf_file: str,
    wf_name: str,
) -> dict[str, Any] | None:
    """Prefer the event payload's workflow_run if it matches this workflow and is newer than API."""
    if event_run is None:
        return api_run
    ev_path = os.path.basename(event_run.get("path") or "")
    ev_name = event_run.get("name") or ""
    if ev_path != wf_file and ev_name != wf_name:
        return api_run
    if api_run is None or int(event_run.get("id", 0)) >= int(api_run.get("id", 0)):
        return event_run
    return api_run


def escape_cell(text: str) -> str:
    return text.replace("|", "\\|").replace("`", "'").replace("\n", " ").strip()


def format_timestamp(iso: str | None) -> str:
    if not iso:
        return "-"
    # "2026-11-30T20:40:14Z" -> "2026-11-30 20:40"
    return iso.replace("T", " ")[:16]


def summarize_failed_jobs(jobs: list[dict[str, Any]]) -> str:
    bad = [
        j for j in jobs if (j.get("conclusion") or "unknown") not in OK_JOB_CONCLUSIONS
    ]
    if not bad:
        return "(no failed job details)"
    parts = [
        f"`{escape_cell(j.get('name') or 'unnamed')}` ({j.get('conclusion') or 'unknown'})"
        for j in bad[:MAX_JOBS_SHOWN]
    ]
    if len(bad) > MAX_JOBS_SHOWN:
        parts.append(f"+{len(bad) - MAX_JOBS_SHOWN} more")
    return ", ".join(parts)


def find_tracking_issue(issues: list[dict[str, Any]]) -> dict[str, Any] | None:
    """Find the single tracking issue by marker (falling back to exact title), preferring open."""
    by_marker = [i for i in issues if MARKER_PREFIX in (i.get("body") or "")]
    candidates = by_marker or [i for i in issues if i.get("title") == ISSUE_TITLE]
    if not candidates:
        return None
    open_issues = [i for i in candidates if i.get("state") == "open"]
    pool = open_issues or candidates
    pool.sort(key=lambda i: i.get("updated_at") or "", reverse=True)
    return pool[0]


def parse_marker_state(body: str | None) -> dict[str, int]:
    """Extract `{workflow_name: run_id}` from the hidden state comment."""
    if not body:
        return {}
    match = MARKER_RE.search(body)
    if not match:
        return {}
    try:
        data = json.loads(match.group(1))
    except json.JSONDecodeError:
        return {}
    failing = data.get("failing")
    if not isinstance(failing, dict):
        return {}
    return {str(k): int(v) for k, v in failing.items() if isinstance(v, int)}


def render_issue_body(
    statuses: list[dict[str, Any]],
    branch: str,
) -> str:
    failing = [s for s in statuses if s["failing"]]
    passing = [s for s in statuses if not s["failing"]]

    state = {"failing": {s["name"]: s["run_id"] for s in failing}}
    marker = f"<!-- scheduled-workflows-health {json.dumps(state, sort_keys=True)} -->"

    lines = [
        marker,
        "Tracking issue maintained automatically by [`.github/workflows/scheduled-health.yml`](.github/workflows/scheduled-health.yml).",
        f"Updated when a scheduled workflow on `{branch}` completes; closes automatically once every tracked scheduled workflow passes.",
        "",
    ]

    if failing:
        lines.extend(
            [
                "### Failing or cut-off scheduled workflows",
                "",
                "| Workflow | Conclusion | Failed / cut-off jobs | Run | Commit | Completed (UTC) |",
                "|---|---|---|---|---|---|",
            ]
        )
        for s in failing:
            run_link = f"[#{s['run_id']}]({s['html_url']})"
            sha = f"`{s['sha'][:8]}`" if s["sha"] else "-"
            lines.append(
                f"| {escape_cell(s['name'])} | `{s['conclusion']}` | {s['failed_jobs']} "
                f"| {run_link} | {sha} | {format_timestamp(s['completed_at'])} |"
            )
        lines.append("")
    else:
        lines.extend([f"All tracked scheduled workflows on `{branch}` are passing.", ""])

    if passing:
        lines.extend(
            [
                "### Passing scheduled workflows",
                "",
                "| Workflow | Run | Commit | Completed (UTC) |",
                "|---|---|---|---|",
            ]
        )
        for s in passing:
            if s["run_id"] is None:
                lines.append(f"| {escape_cell(s['name'])} | _(no scheduled runs yet)_ | - | - |")
            else:
                run_link = f"[#{s['run_id']}]({s['html_url']})"
                sha = f"`{s['sha'][:8]}`" if s["sha"] else "-"
                lines.append(
                    f"| {escape_cell(s['name'])} | {run_link} | {sha} | {format_timestamp(s['completed_at'])} |"
                )
        lines.append("")

    return "\n".join(lines)


def format_transition_comment(
    statuses: list[dict[str, Any]],
    newly_failing: list[str],
    newly_recovered: list[str],
    *,
    reopened: bool = False,
    closing: bool = False,
) -> str:
    by_name = {s["name"]: s for s in statuses}
    lines: list[str] = []
    if closing:
        lines.append("All tracked scheduled workflows are passing again.")
        if newly_recovered:
            lines.append("")
            for name in newly_recovered:
                s = by_name[name]
                lines.append(f"- Recovered: **{name}** ([#{s['run_id']}]({s['html_url']}))")
        return "\n".join(lines)

    if reopened:
        lines.append("Reopened: scheduled workflow failure detected.")
        lines.append("")

    for name in newly_failing:
        s = by_name[name]
        lines.append(
            f"- Failing: **{name}** (`{s['conclusion']}`) — {s['failed_jobs']} "
            f"([#{s['run_id']}]({s['html_url']}))"
        )
    for name in newly_recovered:
        s = by_name[name]
        lines.append(f"- Recovered: **{name}** ([#{s['run_id']}]({s['html_url']}))")
    return "\n".join(lines)


def collect_statuses(
    client: GitHubClient,
    branch: str,
    event_run: dict[str, Any] | None,
) -> list[dict[str, Any]]:
    statuses: list[dict[str, Any]] = []
    for wf_file, wf_name in TRACKED_WORKFLOWS:
        api_run = client.get_latest_scheduled_run(wf_file, branch)
        run = select_latest_run(api_run, event_run, wf_file, wf_name)
        if run is None:
            statuses.append(
                {
                    "file": wf_file,
                    "name": wf_name,
                    "failing": False,
                    "run_id": None,
                    "conclusion": None,
                    "html_url": None,
                    "sha": "",
                    "completed_at": None,
                    "failed_jobs": "",
                }
            )
            continue

        conclusion = run.get("conclusion") or "unknown"
        is_failing = conclusion not in OK_RUN_CONCLUSIONS
        failed_jobs = ""
        if is_failing:
            jobs = client.get_run_jobs(int(run["id"]))
            failed_jobs = summarize_failed_jobs(jobs)

        statuses.append(
            {
                "file": wf_file,
                "name": wf_name,
                "failing": is_failing,
                "run_id": int(run["id"]),
                "conclusion": conclusion,
                "html_url": run.get("html_url") or "",
                "sha": run.get("head_sha") or "",
                "completed_at": run.get("updated_at") or run.get("created_at"),
                "failed_jobs": failed_jobs,
            }
        )
    return statuses


def reconcile_issue(
    client: GitHubClient,
    statuses: list[dict[str, Any]],
    branch: str,
) -> dict[str, Any]:
    """Create, update, reopen, or close the tracking issue. Returns an action summary dict."""
    issues = client.list_ci_issues()
    existing = find_tracking_issue(issues)
    new_body = render_issue_body(statuses, branch)

    curr_failing = {s["name"] for s in statuses if s["failing"]}
    prev_failing = set(parse_marker_state(existing.get("body") if existing else None).keys())

    if curr_failing:
        if existing is None:
            created = client.create_issue(ISSUE_TITLE, new_body, [ISSUE_LABEL])
            return {
                "action": "created",
                "issue": created.get("number"),
                "failing": sorted(curr_failing),
                "body": new_body,
                "comment": None,
            }

        number = int(existing["number"])
        if existing.get("state") != "open":
            client.update_issue(number, {"state": "open", "body": new_body})
            comment = format_transition_comment(
                statuses, sorted(curr_failing), [], reopened=True
            )
            client.comment_issue(number, comment)
            return {
                "action": "reopened",
                "issue": number,
                "failing": sorted(curr_failing),
                "body": new_body,
                "comment": comment,
            }

        body_changed = (existing.get("body") or "").strip() != new_body.strip()
        if body_changed:
            client.update_issue(number, {"body": new_body})

        newly_failing = sorted(curr_failing - prev_failing)
        newly_recovered = sorted(prev_failing - curr_failing)
        comment: str | None = None
        if newly_failing or newly_recovered:
            comment = format_transition_comment(statuses, newly_failing, newly_recovered)
            client.comment_issue(number, comment)
        return {
            "action": "updated" if (body_changed or comment) else "unchanged",
            "issue": number,
            "failing": sorted(curr_failing),
            "body": new_body,
            "comment": comment,
        }

    # All tracked scheduled workflows are passing.
    if existing is not None and existing.get("state") == "open":
        number = int(existing["number"])
        client.update_issue(
            number,
            {"state": "closed", "state_reason": "completed", "body": new_body},
        )
        newly_recovered = sorted(prev_failing)
        comment = format_transition_comment(statuses, [], newly_recovered, closing=True)
        client.comment_issue(number, comment)
        return {
            "action": "closed",
            "issue": number,
            "failing": [],
            "body": new_body,
            "comment": comment,
        }

    return {
        "action": "noop",
        "issue": existing.get("number") if existing else None,
        "failing": [],
        "body": new_body,
        "comment": None,
    }


def write_step_summary(result: dict[str, Any], dry_run: bool) -> None:
    summary_path = os.environ.get("GITHUB_STEP_SUMMARY")
    if not summary_path:
        return
    tag = " (dry-run)" if dry_run else ""
    with open(summary_path, "a", encoding="utf-8") as f:
        f.write(f"### Scheduled workflows health{tag}\n\n")
        f.write(f"- Action: `{result['action']}`")
        if result["issue"]:
            f.write(f" (issue #{result['issue']})")
        f.write("\n")
        if result["failing"]:
            f.write(f"- Failing: {', '.join(result['failing'])}\n")
        else:
            f.write("- Failing: none\n")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--repo",
        default=os.environ.get("GITHUB_REPOSITORY", ""),
        help="GitHub repository in OWNER/REPO format (default: $GITHUB_REPOSITORY)",
    )
    parser.add_argument(
        "--branch",
        default="main",
        help="Branch whose scheduled runs are checked (default: main)",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Query GitHub read-only and print the planned issue update without mutating issues",
    )
    args = parser.parse_args(argv)
    if not args.repo:
        print("error: --repo or GITHUB_REPOSITORY is required", file=sys.stderr)
        return 2

    client = GitHubClient(args.repo, dry_run=args.dry_run)
    event_run = load_event_workflow_run(os.environ.get("GITHUB_EVENT_PATH"), args.branch)
    statuses = collect_statuses(client, args.branch, event_run)
    result = reconcile_issue(client, statuses, args.branch)
    write_step_summary(result, args.dry_run)

    print(
        f"scheduled-health: action={result['action']} issue={result['issue']} "
        f"failing={result['failing']}"
    )
    if args.dry_run:
        print("\n--- Planned issue body ---")
        print(result["body"])
        if result["comment"]:
            print("--- Planned comment ---")
            print(result["comment"])
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
