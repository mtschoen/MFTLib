"""Find a merge-train run that already verified a main push's exact tree, failing open.

Prints the id of the newest completed `test.yml` merge-train run whose commit has a tree
byte-identical to `HEAD^{tree}`, or nothing. The run is named only when it concluded
`success` and every job in `REQUIRED_JOBS` (the display names the jobs API reports)
concluded `success`. Merge-train runs execute every step (path filtering applies to pull requests
only), so a pull request run is never evidence. Every other outcome, including any API or
git error, prints nothing and the caller runs every gate. Diagnostics go to standard error.
"""

import json
import os
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request

RUN_PAGE_SIZE = 50
RUN_PAGE_LIMIT = 4
MERGE_TRAIN_PREFIX = "pr-crew/merge-train/"
WORKFLOW = "test.yml"
REQUIRED_JOBS = (
    "Test (core)",
    "Test (Windows)",
    "Test (Linux)",
    "docs",
    "linux-package",
)
FAILURES = (urllib.error.URLError, OSError, ValueError, KeyError, TypeError)


class Refusal(Exception):
    """A matched run that cannot be trusted; the message says why."""


class ForgeClient:
    """Read-only Gitea REST client for one repository."""

    def __init__(self, server, repository, token):
        self._base = f"{server}/api/v1/repos/{repository}/"
        self._token = token

    def get(self, path, query=None):
        address = self._base + path
        if query:
            address += "?" + urllib.parse.urlencode(query)
        request = urllib.request.Request(
            address, headers={"Authorization": f"token {self._token}"}
        )
        with urllib.request.urlopen(request, timeout=60) as response:
            return json.loads(response.read())


def workflow_file(run):
    return run["path"].split("@", 1)[0]


def candidate_runs(runs):
    """Completed merge-train runs of the workflow, newest first, one per commit (its newest run)."""
    selected = [
        run
        for run in runs
        if workflow_file(run) == WORKFLOW
        and run["status"] == "completed"
        and run["event"] == "push"
        and (run.get("head_branch") or "").startswith(MERGE_TRAIN_PREFIX)
    ]
    newest_first = sorted(selected, key=lambda run: run["id"], reverse=True)
    seen = set()
    unique = []
    for run in newest_first:
        if run["head_sha"] not in seen:
            seen.add(run["head_sha"])
            unique.append(run)
    return unique


def recent_runs(client):
    runs = []
    for page in range(1, RUN_PAGE_LIMIT + 1):
        batch = client.get("actions/runs", {"page": page, "limit": RUN_PAGE_SIZE})[
            "workflow_runs"
        ]
        runs.extend(batch)
        if len(batch) < RUN_PAGE_SIZE:
            break
    return runs


def commit_tree(client, commit):
    query = {"stat": "false", "verification": "false", "files": "false"}
    return client.get(f"git/commits/{commit}", query)["commit"]["tree"]["sha"]


def require_verified(client, run):
    if run["conclusion"] != "success":
        raise Refusal(f"run {run['id']} concluded {run['conclusion']}")
    jobs = client.get(f"actions/runs/{run['id']}/jobs", {"limit": RUN_PAGE_SIZE})[
        "jobs"
    ]
    conclusions = {}
    for job in jobs:
        conclusions.setdefault(job["name"], []).append(job["conclusion"])
    for name in REQUIRED_JOBS:
        if conclusions.get(name) != ["success"]:
            raise Refusal(
                f"run {run['id']} job '{name}' concluded {conclusions.get(name)}"
            )


def find_verified_run(client, tree):
    """The id of the verified run for `tree`; Refusal says why there is none."""
    examined = 0
    for run in candidate_runs(recent_runs(client)):
        examined += 1
        if commit_tree(client, run["head_sha"]) != tree:
            continue
        require_verified(client, run)
        return run
    raise Refusal(
        f"none of the {examined} merge-train commits in the newest {RUN_PAGE_LIMIT * RUN_PAGE_SIZE} runs has tree {tree}"
    )


def head_tree():
    result = subprocess.run(
        ["git", "rev-parse", "HEAD^{tree}"], capture_output=True, text=True, check=False
    )
    if result.returncode:
        raise ValueError("git rev-parse HEAD^{tree} failed: " + result.stderr.strip())
    return result.stdout.strip()


def lookup(client, tree):
    """(run, None) when a run verified the tree, else (None, why not). Any failure means no reuse."""
    try:
        return find_verified_run(client, tree), None
    except Refusal as refusal:
        return None, str(refusal)
    except FAILURES as error:
        return None, f"lookup failed ({type(error).__name__}: {error})"


def main(environment=None):
    environment = os.environ if environment is None else environment
    if (
        environment.get("GITHUB_EVENT_NAME") != "push"
        or environment.get("GITHUB_REF") != "refs/heads/main"
    ):
        reason = "not a push to main"
        run = None
    elif not environment.get("VERIFIED_TREE_TOKEN"):
        reason = "VERIFIED_TREE_TOKEN is empty"
        run = None
    else:
        client = ForgeClient(
            environment["GITHUB_SERVER_URL"],
            environment["GITHUB_REPOSITORY"],
            environment["VERIFIED_TREE_TOKEN"],
        )
        try:
            run, reason = lookup(client, head_tree())
        except ValueError as error:
            run, reason = None, str(error)
    if run is None:
        print(
            f"Not reusing an earlier run: {reason}. Every gate runs on this commit.",
            file=sys.stderr,
        )
        return 0
    print(
        f"Reusing run {run['id']}: merge-train commit {run['head_sha']} has this commit's exact tree and"
        " passed every test.yml job, so the build and test steps are skipped here.",
        file=sys.stderr,
    )
    print(run["id"])
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
