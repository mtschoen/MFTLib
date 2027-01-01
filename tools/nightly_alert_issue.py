"""Keep three fixed-title forge issues in step with the nightly runs of .gitea/workflows/test.yml and macos-tests.yml.

results (job nightly-alert, the default): a nightly with a failed or cancelled job files the issue "Nightly test run
failed", or comments on it when it is already open; a nightly with none comments on an open one and closes it.
decrease (job publish-report): when the nightly measured lower coverage than the previous nightly, files the issue
"Nightly coverage decreased", or comments on it when it is already open. A decrease itself does not fail the run, but a
delivery failure prevents report publication. The issue is closed by hand.
macos (job macos-alert of macos-tests.yml): as results, for the nightly macOS run and its own issue "Nightly macOS test
run failed", so neither workflow comments on or closes the other's issue.

An issue is found by its exact title among open issues (pull requests excluded), never by fuzzy search.

Environment: RUN_URL, GITEA_TOKEN, SERVER_URL, REPOSITORY; DATE (optional, defaults to today in UTC); for results and
macos, RESULTS ("<job>=<result>" words, the needs results of the nightly jobs); for results, optionally, FLOOR_FAILURES (the figures
below their coverage thresholds, separated by semicolons, as the coverage-floor job reports them); for decrease,
DECREASES (one decrease per line, as tools/coverage_decrease.py prints them).

Every forge call goes through one callable, api(method, path, body=None), which returns the decoded JSON response. The
tests in tools/test_nightly_alert_issue.py replace it.
"""

import argparse
import json
import os
import sys
import time
import urllib.error
import urllib.request
from typing import NamedTuple

FAILURE_TITLE = "Nightly test run failed"
DECREASE_TITLE = "Nightly coverage decreased"
MACOS_FAILURE_TITLE = "Nightly macOS test run failed"
PAGE_SIZE = 50
MAXIMUM_PAGES = 40

FAILURE_BODY = """## Mechanism

The scheduled nightly run of the test workflow failed. The full-suite coverage gates (Windows and Linux, managed and native, each figure against its own threshold in tools/nightly-coverage-floors.json) and the tests that write MFT dump files run only there, so this failure is not seen on pull requests or main pushes.

## Evidence

{evidence}

## Detection

The nightly-alert job of the test workflow files this issue, or comments on it, after each failed nightly.

## Done when

A nightly run passes. That run comments and closes this issue."""

MACOS_FAILURE_BODY = """## Mechanism

The scheduled nightly run of the macOS test workflow failed. The full suite and the tests that write MFT dump files run on macOS only there, so this failure is not seen on pull requests or main pushes.

## Evidence

{evidence}

## Detection

The macos-alert job of the macos-tests workflow files this issue, or comments on it, after each failed nightly.

## Done when

A macOS nightly run passes. That run comments and closes this issue."""

DECREASE_BODY = """## Mechanism

The nightly run measured a figure 0.1 points or more lower than the previous nightly on main, or than the figure recorded in tools/nightly-coverage-floors.json. A decrease is advisory; a figure below its threshold fails the nightly and is reported by the failure issue, and a drop of more than 10 points rejects the Windows measurement.

## Evidence

{evidence}

## Detection

The publish-report job of the test workflow compares the report it publishes with the previous one and with the recorded figures (tools/coverage_decrease.py) and files this issue, or comments on it, on any decrease.

## Done when

The decrease is explained or the coverage is restored, and someone closes this issue by hand."""


class FailureAlert(NamedTuple):
    """The issue one workflow's nightly keeps: its exact title, its body and the comment that closes it."""

    title: str
    body: str
    passed: str


TEST_ALERT = FailureAlert(FAILURE_TITLE, FAILURE_BODY, "The nightly run passed.")
MACOS_ALERT = FailureAlert(
    MACOS_FAILURE_TITLE, MACOS_FAILURE_BODY, "The nightly macOS run passed."
)


class ForgeError(Exception):
    """A forge call failed or the environment is incomplete; the message is for standard error."""


class ForgeClient:
    """The Gitea REST calls the alert needs, authenticated with a token."""

    def __init__(self, server_url, repository, token, urlopen=urllib.request.urlopen):
        self.base = f"{server_url}/api/v1/repos/{repository}"
        self.token = token
        self.urlopen = urlopen

    def __call__(self, method, path, body=None):
        headers = {"Authorization": f"token {self.token}"}
        data = None
        if method != "GET":
            headers["Content-Type"] = "application/json"
            data = json.dumps(body).encode("utf-8")
        request = urllib.request.Request(
            self.base + path, data=data, headers=headers, method=method
        )
        try:
            with self.urlopen(request) as response:
                return json.loads(response.read().decode("utf-8") or "null")
        except urllib.error.HTTPError as error:
            raise ForgeError(f"{method} {path}: HTTP {error.code}") from error
        except (urllib.error.URLError, OSError) as error:
            raise ForgeError(f"{method} {path}: {error}") from error


def find_open_issue(api, title):
    """The number of the open issue titled exactly `title`, or None."""
    for page in range(1, MAXIMUM_PAGES + 1):
        issues = api(
            "GET",
            f"/issues?state=open&type=issues&limit={PAGE_SIZE}&page={page}",
        )
        for issue in issues:
            if issue["title"] == title:
                return issue["number"]
        if len(issues) < PAGE_SIZE:
            return None
    return None


def require_hold_label_id(api):
    """Resolve the existing repository label before creating a self-closing macOS notice."""
    for page in range(1, MAXIMUM_PAGES + 1):
        labels = api("GET", f"/labels?limit={PAGE_SIZE}&page={page}")
        for label in labels:
            if label.get("name") == "queue:wait":
                label_id = label.get("id")
                if type(label_id) is int and label_id > 0:
                    return label_id
                raise ForgeError("Repository label queue:wait has an invalid ID")
        if len(labels) < PAGE_SIZE:
            break
    raise ForgeError("Repository label queue:wait was not found")


def failed_jobs(results):
    """The failed or cancelled job names in RESULTS, in order."""
    failed = []
    for word in results.split():
        name, _, result = word.partition("=")
        outcome = result if "=" in word else word
        if outcome in ("failure", "cancelled"):
            failed.append(name)
        elif outcome not in ("success", "skipped"):
            raise ForgeError(f"Unexpected job result: {word}")
    return failed


def file_or_comment(api, title, comment, body):
    """Comment on the open issue titled `title`, or file it with `body`; returns the outcome line."""
    number = find_open_issue(api, title)
    if number is not None:
        api("POST", f"/issues/{number}/comments", {"body": comment})
        return f"commented {number}"
    payload = {"title": title, "body": body}
    if title == MACOS_ALERT.title:
        payload["labels"] = [require_hold_label_id(api)]
    created = api("POST", "/issues", payload)
    return f"created {created['number']}"


def report_results(api, results, run_url, date, floor_failures="", alert=TEST_ALERT):
    """File, update or close `alert`'s failure issue from the nightly job results; returns the outcome line.

    `floor_failures` names the figures below their thresholds; they are listed in the evidence of a failure."""
    failed = failed_jobs(results)
    if failed:
        evidence = f"- {date}: failed jobs: {' '.join(failed)}"
        figures = [
            figure.strip() for figure in floor_failures.split(";") if figure.strip()
        ]
        if figures:
            bullet = "\n  - "
            evidence += f"\n- Coverage below threshold:{bullet}{bullet.join(figures)}"
        evidence += f"\n- Run: {run_url}"
        return file_or_comment(
            api,
            alert.title,
            f"Failed again.\n\n{evidence}",
            alert.body.format(evidence=evidence),
        )
    number = find_open_issue(api, alert.title)
    if number is None:
        return "none"
    comment = f"{alert.passed}\n\n- {date}\n- Run: {run_url}"
    api("POST", f"/issues/{number}/comments", {"body": comment})
    api("PATCH", f"/issues/{number}", {"state": "closed"})
    return f"closed {number}"


def report_decrease(api, decreases, run_url, date):
    """File or update the coverage decrease issue; returns the outcome line. Never closes it."""
    if not decreases.strip():
        return "none"
    bullet = "\n  - "
    evidence = (
        f"- {date}, against the previous nightly or recorded figures:{bullet}"
        f"{decreases.replace(chr(10), bullet)}\n- Run: {run_url}"
    )
    return file_or_comment(
        api,
        DECREASE_TITLE,
        f"Coverage decreased again.\n\n{evidence}",
        DECREASE_BODY.format(evidence=evidence),
    )


def required_environment(environment, name):
    try:
        return environment[name]
    except KeyError:
        raise ForgeError(f"{name} is not set") from None


def run(mode, environment, api=None):
    """Run one mode against `environment`; `api` defaults to the forge named there."""
    if api is None:
        api = ForgeClient(
            required_environment(environment, "SERVER_URL"),
            required_environment(environment, "REPOSITORY"),
            required_environment(environment, "GITEA_TOKEN"),
        )
    run_url = required_environment(environment, "RUN_URL")
    date = environment.get("DATE") or time.strftime("%Y-%m-%d", time.gmtime())
    if mode == "decrease":
        return report_decrease(
            api, required_environment(environment, "DECREASES"), run_url, date
        )
    if mode == "macos":
        return report_results(
            api,
            required_environment(environment, "RESULTS"),
            run_url,
            date,
            alert=MACOS_ALERT,
        )
    return report_results(
        api,
        required_environment(environment, "RESULTS"),
        run_url,
        date,
        environment.get("FLOOR_FAILURES", ""),
    )


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument(
        "mode",
        nargs="?",
        choices=("results", "decrease", "macos"),
        default="results",
    )
    arguments = parser.parse_args(argv)
    try:
        outcome = run(arguments.mode, os.environ)
    except ForgeError as error:
        parser.exit(1, f"{parser.prog}: {error}\n")
    sys.stdout.write(outcome + "\n")


if __name__ == "__main__":
    main()
