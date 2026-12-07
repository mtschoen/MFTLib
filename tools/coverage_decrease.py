"""List the coverage measurements that decreased between two generated test reports.

The nightly run compares the TEST-REPORT.md it is about to publish with the one main carries (the previous
nightly's). Any decrease in managed line or branch coverage, per platform, or in Linux native line coverage is printed
one per line; nothing is printed when no measurement decreased. The rule follows schoen-lab's ci/test_delta.py: a
drop is any measured value lower than its baseline, with no tolerance, and it is advice, never a failure. A
measurement missing from either report (a skipped Windows run, a first report) is not compared.
"""

import argparse
import re
import sys
from decimal import Decimal
from pathlib import Path

PERCENT = r"([0-9]+(?:\.[0-9]+)?)%"


def measurements(text):
    """Map (platform, measure) to its percentage for every coverage figure in a generated report."""
    values = {}
    platform = None
    lines = text.splitlines()
    for index, line in enumerate(lines):
        heading = re.fullmatch(r"## (.+)", line)
        if heading:
            platform = heading.group(1).strip()
            continue
        if platform is None:
            continue
        if line.startswith("| Managed coverage |") and index + 2 < len(lines):
            row = re.fullmatch(
                rf"\| [^|]+ \| {PERCENT} \| {PERCENT} \|", lines[index + 2]
            )
            if row:
                values[(platform, "managed line")] = Decimal(row.group(1))
                values[(platform, "managed branch")] = Decimal(row.group(2))
        native = re.fullmatch(rf"Native coverage: lines: {PERCENT} .*", line)
        if native:
            values[(platform, "native line")] = Decimal(native.group(1))
    return values


def decreases(previous_text, current_text):
    """Describe each measurement lower in the current report than in the previous one."""
    previous = measurements(previous_text)
    current = measurements(current_text)
    found = []
    for key in sorted(previous.keys() & current.keys()):
        before, after = previous[key], current[key]
        if after < before:
            platform, measure = key
            found.append(
                f"{platform} {measure}: {before}% -> {after}% ({after - before})"
            )
    return found


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--previous", type=Path, required=True)
    parser.add_argument("--current", type=Path, required=True)
    arguments = parser.parse_args(argv)
    try:
        previous_text = arguments.previous.read_text(encoding="utf-8-sig")
        current_text = arguments.current.read_text(encoding="utf-8-sig")
    except OSError as error:
        parser.exit(1, f"{parser.prog}: {error}\n")
    for line in decreases(previous_text, current_text):
        sys.stdout.write(line + "\n")


if __name__ == "__main__":
    main()
