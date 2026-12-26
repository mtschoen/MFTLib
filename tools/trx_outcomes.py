"""Read the outcomes of a VSTest TRX file.

skipped TRX ALLOWLIST: fail when the run holds no result, or when a test was skipped that ALLOWLIST does not name. The
core selection runs the same tests on every operating system, so a skip there means the test needs the OsSpecific
category or the host lacks something. ALLOWLIST holds one fully qualified test name per line followed by " # " and the
reason; blank lines and lines starting with "#" are ignored.

passed TRX: succeed only when the run completed, at least one test passed and every executed test passed.
scripts/run-tests-linux.sh uses it to tell a failed coverage collection from failed tests.
"""

import argparse
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

RAN = {"passed", "failed", "error", "timeout", "aborted"}


class TrxError(Exception):
    """The TRX file or the allowlist cannot be read; the message says why."""


def local_name(node):
    return node.tag.rsplit("}", 1)[-1]


def nodes(root, name):
    return [node for node in root.iter() if local_name(node) == name]


def load(path):
    try:
        root = ET.parse(path).getroot()
    except (OSError, ET.ParseError) as error:
        raise TrxError(f"Cannot read the TRX file '{path}': {error}") from error
    if local_name(root) != "TestRun":
        raise TrxError(f"'{path}' is not a TRX file: its root is {local_name(root)}")
    return root


def qualified_names(root):
    """Fully qualified method name by test id; every row of a data-driven test shares one."""
    names = {}
    for definition in nodes(root, "UnitTest"):
        for method in nodes(definition, "TestMethod"):
            type_name = method.get("className", "").split(",", 1)[0].strip()
            names[definition.get("id")] = f"{type_name}.{method.get('name', '')}"
    return names


def skip_message(result):
    texts = [
        (node.text or "").strip()
        for name in ("Message", "StdOut")
        for node in nodes(result, name)
    ]
    return next((" ".join(text.split()) for text in texts if text), "no skip message")


def skipped_tests(root):
    """(fully qualified name, skip message) of every result that did not run, in file order."""
    names = qualified_names(root)
    results = nodes(root, "UnitTestResult")
    if not results:
        raise TrxError("the TRX file records no test result")
    return [
        (names.get(result.get("testId"), result.get("testName")), skip_message(result))
        for result in results
        if result.get("outcome", "").lower() not in RAN
    ]


def read_allowlist(path):
    try:
        lines = Path(path).read_text(encoding="utf-8").splitlines()
    except OSError as error:
        raise TrxError(f"Cannot read the allowlist '{path}': {error}") from error
    allowed = set()
    for number, line in enumerate(lines, 1):
        text = line.strip()
        if not text or text.startswith("#"):
            continue
        name, separator, reason = text.partition(" # ")
        if not separator or not reason.strip():
            raise TrxError(f"{path}:{number}: '{text}' gives no reason after ' # '")
        allowed.add(name.strip())
    return allowed


def every_test_passed(root):
    summaries = nodes(root, "ResultSummary")
    counters = nodes(root, "Counters")
    if len(summaries) != 1 or len(counters) != 1:
        return False
    counts = {name: counters[0].get(name) for name in ("passed", "executed", "failed")}
    return (
        summaries[0].get("outcome") == "Completed"
        and counts["failed"] == "0"
        and (counts["passed"] or "").isdecimal()
        and int(counts["passed"]) > 0
        and counts["executed"] == counts["passed"]
    )


def check_skipped(trx, allowlist):
    allowed = read_allowlist(allowlist)
    skipped = skipped_tests(load(trx))
    unexpected = [(name, message) for name, message in skipped if name not in allowed]
    for name, message in unexpected:
        print(f"::error::Skipped: {name}: {message}")
    if unexpected:
        print(
            f"{len(unexpected)} core test(s) were skipped on this host. Mark a test bound to one operating system"
            f' [TestCategory("OsSpecific")], or name it with its reason in {allowlist}.'
        )
        return 1
    print(f"No unexpected skipped test ({len(skipped)} allowed).")
    return 0


def main(arguments=None):
    parser = argparse.ArgumentParser(description="Read the outcomes of a TRX file.")
    commands = parser.add_subparsers(dest="command", required=True)
    skipped = commands.add_parser("skipped")
    skipped.add_argument("trx")
    skipped.add_argument("allowlist")
    commands.add_parser("passed").add_argument("trx")
    options = parser.parse_args(arguments)
    try:
        if options.command == "skipped":
            return check_skipped(options.trx, options.allowlist)
        return 0 if every_test_passed(load(options.trx)) else 1
    except TrxError as error:
        print(error, file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
