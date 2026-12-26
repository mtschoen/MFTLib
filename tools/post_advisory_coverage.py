"""Post the core test run's managed coverage as the advisory `pr-crew/coverage` commit status.

Pull requests and merge-train pushes only. The status is always success, whatever the number: the nightly run is the
coverage gate. A measurement that cannot be read, or whose tests failed, is posted as "coverage unavailable: <cause>",
because the merge train waits for a terminal status on its batch commit. Only a failed POST exits 1.

The description names the operating system that measured. It must not read exactly "N% line coverage": that form is the
nightly baseline scripts/coverage-status.ps1 looks for.

Environment: GITHUB_SERVER_URL, GITHUB_REPOSITORY, GITHUB_SHA, GITHUB_RUN_ID, GITHUB_TOKEN, TESTS_OUTCOME (the outcome
of the test step) and, optionally, GITHUB_STEP_SUMMARY.
"""

import argparse
import json
import os
import re
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET
from decimal import ROUND_HALF_UP, Decimal

CONTEXT = "pr-crew/coverage"
HEADING = "### Managed coverage, pull request selection (advisory)"
CAUSE_LIMIT = 160
RATE = re.compile(r"[01](\.[0-9]+)?")


def percentage(root, name):
    text = root.get(name, "")
    if not RATE.fullmatch(text) or Decimal(text) > 1:
        raise ValueError(f"invalid Cobertura {name}")
    return (Decimal(text) * 100).quantize(Decimal("0.01"), ROUND_HALF_UP)


def measure(path, tests_outcome):
    """(line, branch) percentages of the Cobertura report; ValueError or OSError says why there are none."""
    if tests_outcome != "success":
        raise ValueError(f"tests {tests_outcome or 'did not run'}")
    try:
        root = ET.parse(path).getroot()
    except ET.ParseError as error:
        raise ValueError(f"unreadable Cobertura report: {error}") from error
    if root.tag != "coverage":
        raise ValueError("no Cobertura report")
    return percentage(root, "line-rate"), percentage(root, "branch-rate")


def describe(path, tests_outcome, system):
    """The status description and the job summary text."""
    try:
        line, branch = measure(path, tests_outcome)
    except (ValueError, OSError) as error:
        cause = str(error).splitlines()[0][:CAUSE_LIMIT]
        description = f"coverage unavailable: {cause}"
        return description, f"{HEADING}\n\n{description}.\n"
    summary = (
        f"{HEADING}\n\nLine {line}%, branch {branch}%, measured on {system}.\n\n"
        "Advisory only: the nightly run measures every test with native coverage and gates on it.\n"
    )
    return f"{line}% line coverage (pull request selection, {system})", summary


def post_status(environment, description, urlopen=urllib.request.urlopen):
    server = environment["GITHUB_SERVER_URL"]
    repository = environment["GITHUB_REPOSITORY"]
    body = {
        "context": CONTEXT,
        "state": "success",
        "description": description,
        "target_url": f"{server}/{repository}/actions/runs/{environment['GITHUB_RUN_ID']}",
    }
    request = urllib.request.Request(
        f"{server}/api/v1/repos/{repository}/statuses/{environment['GITHUB_SHA']}",
        data=json.dumps(body).encode(),
        headers={
            "Authorization": f"token {environment['GITHUB_TOKEN']}",
            "Content-Type": "application/json",
        },
        method="POST",
    )
    with urlopen(request, timeout=30):
        pass


def main(arguments=None, environment=None, urlopen=urllib.request.urlopen):
    parser = argparse.ArgumentParser(description="Post advisory managed coverage.")
    parser.add_argument("cobertura")
    parser.add_argument("--system", required=True, help="the system that measured")
    options = parser.parse_args(arguments)
    environment = os.environ if environment is None else environment
    description, summary = describe(
        options.cobertura, environment.get("TESTS_OUTCOME", ""), options.system
    )
    print(description)
    if environment.get("GITHUB_STEP_SUMMARY"):
        with open(environment["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as stream:
            stream.write(summary)
    try:
        post_status(environment, description, urlopen)
    except (urllib.error.URLError, OSError, KeyError) as error:
        print(f"::error::Coverage status could not be posted: {error}")
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
