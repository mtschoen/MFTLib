"""List the coverage measurements that decreased between two generated test reports, or from the recorded figures.

The nightly run compares the TEST-REPORT.md it is about to publish with the one main carries (the previous
nightly's), and with the figures recorded by hand in tools/nightly-coverage-floors.json. Any measurement that dropped by 0.1
points or more is printed one per line; nothing is printed when none did. A drop under 0.1 points is ignored in one
comparison, but the recorded figures do not move with the nights, so ten successive drops of 0.09 add up to 0.9 against
them and are reported. The comparison is exact decimal arithmetic: a drop of exactly 0.10 is reported, 0.09 is not.
Measurements are the combined managed line and branch figures (printed to two decimals; the per-platform managed rows
are published, not compared) and the native figures the report carries. A native line that carries its "(covered out of total)" counts is compared from the counts, not from the
percentage printed to one decimal, so one line flipping is never a 0.1 point drop; a native figure without counts (a
recorded figure) is compared as printed. The rule
follows schoen-lab's ci/test_delta.py apart from that tolerance, and it is advice, never a failure. A measurement
missing from either side (a skipped Windows run, a first report) is not compared.
"""

import argparse
import json
import re
import sys
from decimal import Decimal
from pathlib import Path

PERCENT = r"([0-9]+(?:\.[0-9]+)?)%"
TOLERANCE = Decimal("0.1")
NATIVE_MEASURES = {
    "lines": "native line",
    "functions": "native function",
    "branches": "native branch",
}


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
        # Only the combined managed figures are compared; the per-platform rows are published, not alerted on.
        if (
            platform == "Combined"
            and line.startswith("| Managed coverage |")
            and index + 2 < len(lines)
        ):
            row = re.fullmatch(
                rf"\| [^|]+ \| {PERCENT} \| {PERCENT} \|", lines[index + 2]
            )
            if row:
                values[(platform, "managed line")] = Decimal(row.group(1))
                values[(platform, "managed branch")] = Decimal(row.group(2))
        native = re.fullmatch(
            rf"Native coverage: (lines|functions|branches): {PERCENT}"
            r"(?: \(([0-9]+) out of ([0-9]+)\))?",
            line,
        )
        if native:
            figure = Decimal(native.group(2))
            if native.group(3) and int(native.group(4)) > 0:
                figure = Decimal(int(native.group(3))) * 100 / int(native.group(4))
            values[(platform, NATIVE_MEASURES[native.group(1)])] = figure
    return values


def recorded_measurements(text):
    """Map (platform, measure) to the recorded percentage for every figure in tools/nightly-coverage-floors.json."""
    values = {}
    for name, entry in json.loads(text, parse_float=Decimal, parse_int=Decimal).items():
        platform, _, measure = name.partition(" ")
        values[(platform, measure)] = entry["recorded"]
    return values


def shown(value):
    """A figure as printed: counts-based figures have many digits and print to two decimals."""
    return value if value.as_tuple().exponent >= -2 else value.quantize(Decimal("0.01"))


def drops(before_values, after_values, label=""):
    """Describe each measurement `TOLERANCE` or more lower in `after_values` than in `before_values`."""
    found = []
    for key in sorted(before_values.keys() & after_values.keys()):
        before, after = before_values[key], after_values[key]
        if before - after >= TOLERANCE:
            platform, measure = key
            found.append(
                f"{platform} {measure}: {shown(before)}%{label} -> {shown(after)}% "
                f"({shown(after - before)})"
            )
    return found


def decreases(previous_text, current_text, recorded_text=None):
    """Describe each measurement lower in the current report than in the previous one or the recorded figures."""
    current = measurements(current_text)
    found = []
    if previous_text is not None:
        found += drops(measurements(previous_text), current, "")
    if recorded_text is not None:
        recorded = recorded_measurements(recorded_text)
        # The report names platforms like "Windows unelevated"; the recorded file names the first word.
        found += drops(
            recorded,
            {
                (platform.split()[0], measure): value
                for (platform, measure), value in current.items()
            },
            " recorded",
        )
    return found


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--previous", type=Path)
    parser.add_argument("--recorded", type=Path)
    parser.add_argument("--current", type=Path, required=True)
    arguments = parser.parse_args(argv)

    def read(path):
        return None if path is None else path.read_text(encoding="utf-8-sig")

    try:
        previous_text = read(arguments.previous)
        recorded_text = read(arguments.recorded)
        current_text = read(arguments.current)
        found = decreases(previous_text, current_text, recorded_text)
    except (
        OSError,
        ValueError,
        KeyError,
        TypeError,
        AttributeError,
        ArithmeticError,
    ) as error:
        parser.exit(1, f"{parser.prog}: {error}\n")
    for line in found:
        sys.stdout.write(line + "\n")


if __name__ == "__main__":
    main()
