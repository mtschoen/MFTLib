"""Fail when a nightly coverage figure is below its tracked threshold (tools/nightly-coverage-floors.json).

The nightly coverage floor reads the figures straight from the coverage artifacts of the `windows-coverage` and
`linux-coverage` jobs and compares each with its own threshold. Six figures are gated: the combined managed line
and branch (a line or branch counts as covered when either platform's tests ran it; tools/combine_coverage.py), Windows
native line, and Linux native line, function and branch. Windows native branch is not gated because
Microsoft.CodeCoverage.Console records no native branch data. The per-platform managed figures are published but not
gated. A deliberately skipped Windows run (--windows-skipped) leaves the combined figures not measured: nothing is
gated in their place and no single-platform figure is substituted. A Windows run that ran but left a missing,
unreadable or wrong report fails closed, as does any Linux defect.

A figure that is missing, unreadable or not a number counts as below its threshold. Every violation is printed on
standard output, one per line, naming the figure, its value and its threshold; the exit status is 1 when there is
any. The per-figure table goes to standard error. Pull requests never run this: only the nightly job does.

The same file records the last figure written down by hand for each measurement; tools/coverage_decrease.py compares
the nightly with it, so slow erosion that stays above the threshold is still reported.
"""

import argparse
import json
import re
import sys
from decimal import ROUND_DOWN, Decimal
from pathlib import Path
from xml.etree import ElementTree

from combine_coverage import CombineError, combine

FIGURES = (
    "Combined managed line",
    "Combined managed branch",
    "Windows native line",
    "Linux native line",
    "Linux native function",
    "Linux native branch",
)
HUNDRED = Decimal(100)
SUMMARY_LINE = re.compile(
    r"\s*(lines|functions|branches):\s+([0-9]+(?:\.[0-9]+)?)%\s+\(([0-9]+) out of ([0-9]+)\)\s*",
    re.IGNORECASE,
)


class FigureError(Exception):
    """A figure could not be read; the message says why."""


def percentage(value):
    """A percentage Decimal, or FigureError when it is not a finite Decimal from 0 to 100."""
    if not (isinstance(value, Decimal) and value.is_finite() and 0 <= value <= HUNDRED):
        raise FigureError(f"not a percentage from 0 to 100: {value!r}")
    return value


def rate_percentage(text):
    """Percentage of a Cobertura rate attribute (a fraction from 0 to 1), as an exact Decimal."""
    if not re.fullmatch(r"[0-9]+(?:\.[0-9]+)?", text or ""):
        raise FigureError(f"not a Cobertura rate: {text!r}")
    return percentage(Decimal(text) * HUNDRED)


def cobertura_root(path):
    try:
        root = ElementTree.parse(path).getroot()
    except (OSError, ElementTree.ParseError) as error:
        raise FigureError(f"unreadable {path.name}: {error}") from error
    if root.tag != "coverage":
        raise FigureError(f"{path.name} has no coverage root")
    return root


def combined_figures(windows, linux, notes):
    """The combined managed figures, or the CombineError that stopped them; mismatch statistics go to `notes`."""
    result = combine(windows, linux)
    notes.extend(result.summary())

    def figure(kind):
        try:
            covered, total = result.percent(kind)
        except CombineError as error:
            raise FigureError(str(error)) from error
        return percentage(Decimal(covered) * HUNDRED / Decimal(total))

    return {
        "Combined managed line": lambda: figure("line"),
        "Combined managed branch": lambda: figure("branch"),
    }


def windows_native_figures(path):
    root = cobertura_root(path)
    packages = root.findall("./packages/package[@name='MFTLibNative']")
    if len(packages) != 1:
        raise FigureError(
            f"{path.name} has {len(packages)} MFTLibNative packages, expected one"
        )
    return {
        "Windows native line": lambda: rate_percentage(packages[0].get("line-rate"))
    }


def linux_native_figures(path):
    try:
        lines = path.read_text(encoding="utf-8-sig").splitlines()
    except (OSError, UnicodeDecodeError) as error:
        raise FigureError(f"unreadable {path.name}: {error}") from error
    found = {}
    for line in lines:
        match = SUMMARY_LINE.fullmatch(line)
        if match:
            found.setdefault(match.group(1).lower(), []).append(match.groups()[2:])

    def figure(kind):
        entries = found.get(kind, [])
        if len(entries) != 1:
            raise FigureError(f"{path.name} has {len(entries)} {kind} summaries")
        covered, total = entries[0]
        if int(total) == 0 or int(covered) > int(total):
            raise FigureError(f"{path.name} {kind} counts {covered} of {total}")
        # The counts are exact; the printed percentage is rounded to one decimal.
        return percentage(Decimal(int(covered)) * HUNDRED / Decimal(int(total)))

    return {
        f"Linux native {name}": lambda kind=kind: figure(kind)
        for name, kind in (
            ("line", "lines"),
            ("function", "functions"),
            ("branch", "branches"),
        )
    }


def single_file(directory, name):
    matches = [path for path in directory.rglob(name) if path.is_file()]
    if len(matches) != 1:
        raise FigureError(
            f"{len(matches)} {name} files under {directory}, expected one"
        )
    return matches[0]


def collect(arguments, notes):
    """Map each applicable figure to a zero-argument reader, or to the error that stopped its source."""
    sources = {}

    def load(reader, names):
        try:
            readers = reader()
        except (FigureError, CombineError, OSError, ValueError) as error:
            sources.update(dict.fromkeys(names, FigureError(str(error))))
        else:
            sources.update({name: readers[name] for name in names})

    linux = arguments.linux_artifact
    load(
        lambda: linux_native_figures(single_file(linux, "summary.txt")),
        ("Linux native line", "Linux native function", "Linux native branch"),
    )
    if arguments.windows_skipped:
        notes.append(
            "Combined managed figures: not measured, the Windows run was skipped"
        )
        return sources
    windows = arguments.windows_artifact
    load(
        lambda: combined_figures(windows, linux, notes),
        ("Combined managed line", "Combined managed branch"),
    )
    load(
        lambda: windows_native_figures(
            single_file(windows, "native-coverage.cobertura.xml")
        ),
        ("Windows native line",),
    )
    return sources


def load_floors(path):
    """Map each figure to (threshold, recorded) from the tracked file; any defect is a ValueError."""
    try:
        data = json.loads(
            path.read_text(encoding="utf-8-sig"),
            parse_float=Decimal,
            parse_int=Decimal,
        )
    except (OSError, ValueError) as error:
        raise ValueError(f"unreadable {path}: {error}") from error
    if not isinstance(data, dict) or set(data) != set(FIGURES):
        raise ValueError(
            f"{path} must name exactly these figures: {', '.join(FIGURES)}"
        )
    floors = {}
    for name in FIGURES:
        entry = data[name]
        if not isinstance(entry, dict) or set(entry) != {"threshold", "recorded"}:
            raise ValueError(f"{path} {name} must hold exactly threshold and recorded")
        try:
            floors[name] = (
                percentage(entry["threshold"]),
                percentage(entry["recorded"]),
            )
        except FigureError as error:
            raise ValueError(f"{path} {name}: {error}") from error
    return floors


def violations(floors, sources):
    """The violation lines and the table lines for every gated figure that applies."""
    problems = []
    table = []
    for name in FIGURES:
        if name not in sources:
            continue
        threshold = floors[name][0]
        source = sources[name]
        try:
            if isinstance(source, FigureError):
                raise source
            value = source()
        except FigureError as error:
            problems.append(f"{name}: unavailable ({error}), threshold {threshold}%")
            table.append(f"{name}: unavailable, threshold {threshold}%")
            continue
        # Truncated, not rounded: a value just under its threshold never prints as the threshold.
        shown = value.quantize(Decimal("0.01"), rounding=ROUND_DOWN)
        verdict = "ok" if value >= threshold else "BELOW"
        table.append(f"{name}: {shown}% threshold {threshold}% {verdict}")
        if value < threshold:
            problems.append(f"{name}: {shown}% is below its threshold {threshold}%")
    return problems, table


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    windows = parser.add_mutually_exclusive_group(required=True)
    windows.add_argument("--windows-artifact", type=Path)
    windows.add_argument("--windows-skipped", action="store_true")
    parser.add_argument("--linux-artifact", type=Path, required=True)
    parser.add_argument("--floors", type=Path, required=True)
    arguments = parser.parse_args(argv)
    try:
        floors = load_floors(arguments.floors)
    except ValueError as error:
        sys.stdout.write(f"coverage floors: {error}\n")
        return 1
    notes = []
    problems, table = violations(floors, collect(arguments, notes))
    sys.stderr.write("\n".join([*notes, *table]) + "\n")
    for problem in problems:
        sys.stdout.write(problem + "\n")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
