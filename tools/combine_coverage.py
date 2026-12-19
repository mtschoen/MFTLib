"""Combine the Windows and Linux managed coverage of one nightly into a single line and branch figure.

Both coverage jobs write coverlet's JSON next to the Cobertura file. A line or branch counts as covered when either
platform's tests ran it. Identity is exact: a line is (module, file, class, method, line number) and a branch is that
method plus coverlet's five branch fields (Line, Offset, EndOffset, Path, Ordinal), so "2 of 4" on each platform adds
up to 2, 3 or 4 of 4 according to which outcomes each side hit, never by adding or taking the larger. Files are matched
by repository-relative path (the common directory prefix of a platform's documents is its checkout root), with the
build output directory `obj/<platform>/<configuration>/` collapsed to `obj/` so the same generated source matches.
Coverable generated sources are included; stubs unreachable on any platform are excluded on both platforms, and each
platform excludes only the other platform's generated stubs. Modules are never merged with each other: a source
compiled into three assemblies is three sets of lines.

A method present on one platform only, or on both with different branch sets (platform-specific code), contributes
its lines and branches separately, so the combined figure is never inflated. The counts of each are reported.

Two reports from different commits are refused. Every defect raises CombineError naming the file.
"""

import json
import re
from decimal import Decimal
from pathlib import Path

# A usable pair of reports matches every method (a same-commit, same-compiler pair of nightlies (run 75424) matched 3,417 of
# 3,417 methods and every branch set); a pair whose paths do not line up matches none. Anything under this share of
# methods present on both platforms, or of those with identical branch sets, is a build or path problem, not coverage.
MINIMUM_MATCH = Decimal("0.95")
BRANCH_FIELDS = ("Line", "Offset", "EndOffset", "Path", "Ordinal")


class CombineError(Exception):
    """A report is missing, unreadable, malformed or from another commit; the message names the file."""


def find_marker(directory, label):
    try:
        markers = [
            path for path in Path(directory).rglob("commit.txt") if path.is_file()
        ]
    except OSError as error:
        raise CombineError(f"{label}: cannot search {directory}: {error}") from error
    if len(markers) != 1:
        raise CombineError(
            f"{label}: {len(markers)} commit.txt files under {directory}, expected one"
        )
    return markers[0]


def read_text(path, label):
    """The stripped text of a marker file; unreadable, undecodable and empty files are CombineErrors naming it."""
    try:
        text = path.read_text(encoding="utf-8-sig").strip()
    except (OSError, UnicodeDecodeError) as error:
        raise CombineError(f"{label}: unreadable {path}: {error}") from error
    if not text:
        raise CombineError(f"{label}: {path} is empty")
    return text


def read_commit(directory, label):
    return read_text(find_marker(directory, label), label)


def read_root(directory, label):
    """The checkout root the job recorded beside commit.txt, as slash-separated segments."""
    path = find_marker(directory, label).with_name("checkout-root.txt")
    segments = normalized_segments(read_text(path, label))
    if not segments:
        raise CombineError(f"{label}: {path} names no directory")
    return segments


def find_json(directory, label):
    matches = sorted(
        path
        for path in Path(directory).rglob("*.json")
        if path.is_file() and path.name.startswith("coverage")
    )
    if len(matches) != 1:
        raise CombineError(
            f"{label}: {len(matches)} coverlet JSON files under {directory}, expected one"
        )
    return matches[0]


def normalized_segments(document):
    return [segment for segment in document.replace("\\", "/").split("/") if segment]


def relative_documents(documents, path, root):
    """Map each document to its repository-relative path.

    A document is under the recorded checkout root, or under `/_/`, the root coverlet reports for an assembly built with
    deterministic source paths (ContinuousIntegrationBuild) whose source it cannot find on disk, such as generated
    sources. Any other document is an error naming it.
    """
    relative = {}
    for document in documents:
        segments = normalized_segments(document)
        if document.replace("\\", "/").startswith("/_/"):
            remainder = segments[1:]
        elif [part.casefold() for part in segments[: len(root)]] == [
            part.casefold() for part in root
        ]:
            remainder = segments[len(root) :]
        else:
            raise CombineError(
                f"{path.name}: document {document} is under neither the checkout root "
                f"{'/'.join(root)} nor /_/"
            )
        text = "/".join(remainder)
        relative[document] = re.sub(
            r"(^|/)obj/(?:x64/)?(?:Debug|Release)/", r"\1obj/", text
        )
    return relative


def parse_method(method):
    """The ({line: hits}, {branch identity: hits}) of one coverlet method."""
    lines = {int(line): int(hits) for line, hits in method["Lines"].items()}
    branches = {}
    for branch in method["Branches"]:
        if branch.get("IsReachable", True) is False:
            continue
        identity = tuple(int(branch[field]) for field in BRANCH_FIELDS)
        branches[identity] = max(branches.get(identity, 0), int(branch["Hits"]))
    return lines, branches


def parse_classes(module, document, classes):
    for class_name, class_methods in classes.items():
        for method_name, method in class_methods.items():
            yield (module, document, class_name, method_name), parse_method(method)


def load_platform(path, root):
    """Map method key to ({line: hits}, {branch key: hits}) for one coverlet JSON file."""
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError) as error:
        raise CombineError(f"{path.name}: unreadable: {error}") from error
    if not isinstance(data, dict) or not data:
        raise CombineError(f"{path.name}: not a coverlet module map")
    documents = {
        document
        for module in data.values()
        if isinstance(module, dict)
        for document in module
    }
    relative = relative_documents(documents, path, root)
    methods = {}
    try:
        for module, module_documents in data.items():
            for document, classes in module_documents.items():
                for key, parsed in parse_classes(module, relative[document], classes):
                    if key in methods:
                        raise CombineError(f"{path.name}: duplicate method {key}")
                    methods[key] = parsed
    except (AttributeError, KeyError, TypeError, ValueError) as error:
        raise CombineError(
            f"{path.name}: malformed coverlet JSON ({error!r})"
        ) from error
    return methods


class Combined:
    """The combined figures and the mismatch statistics."""

    def __init__(self, windows, linux):
        self.line_total = self.line_covered = 0
        self.branch_total = self.branch_covered = 0
        self.platform_totals = {}
        self.only_windows = self.only_linux = 0
        self.only_windows_branches = self.only_linux_branches = 0
        self.mismatched = []
        self.methods_on_both = 0
        self.methods_largest = max(len(windows), len(linux))
        for name, methods in (("Windows", windows), ("Linux", linux)):
            lines = sum(len(value[0]) for value in methods.values())
            covered = sum(
                sum(1 for hits in value[0].values() if hits > 0)
                for value in methods.values()
            )
            branches = sum(len(value[1]) for value in methods.values())
            branch_covered = sum(
                sum(1 for hits in value[1].values() if hits > 0)
                for value in methods.values()
            )
            self.platform_totals[name] = (covered, lines, branch_covered, branches)
        for key in sorted(windows.keys() | linux.keys()):
            first, second = windows.get(key), linux.get(key)
            if first is None or second is None:
                present = first or second
                if first is None:
                    self.only_linux += 1
                    self.only_linux_branches += len(present[1])
                else:
                    self.only_windows += 1
                    self.only_windows_branches += len(present[1])
                self.add_lines(first, second)
                self.add_branches(first, second)
                continue
            self.methods_on_both += 1
            if set(first[1]) != set(second[1]):
                self.mismatched.append(
                    (
                        key,
                        len(first[1]),
                        len(second[1]),
                        len(set(first[1]) & set(second[1])),
                    )
                )
            self.add_lines(first, second)
            self.add_branches(first, second)

    def require_matching(self):
        """Refuse a pair of reports that mostly fail to match: the figure would be too low for a reason unrelated to tests."""
        largest = self.methods_largest
        identical = self.methods_on_both - len(self.mismatched)
        if largest == 0 or Decimal(self.methods_on_both) < MINIMUM_MATCH * largest:
            raise CombineError(
                f"only {self.methods_on_both} of {largest} methods exist on both platforms "
                f"(at least {MINIMUM_MATCH * 100:.0f}% required); the reports' paths or builds do not line up"
            )
        if Decimal(identical) < MINIMUM_MATCH * self.methods_on_both:
            raise CombineError(
                f"only {identical} of {self.methods_on_both} shared methods have the same branches on both platforms "
                f"(at least {MINIMUM_MATCH * 100:.0f}% required); the two jobs probably compile with different compilers"
            )

    def add_lines(self, first, second):
        merged = {}
        for side in (first, second):
            for line, hits in (side[0] if side else {}).items():
                merged[line] = max(merged.get(line, 0), hits)
        self.line_total += len(merged)
        self.line_covered += sum(1 for hits in merged.values() if hits > 0)

    def add_branches(self, first, second):
        if first is not None and second is not None and set(first[1]) == set(second[1]):
            merged = {
                identity: max(hits, second[1][identity])
                for identity, hits in first[1].items()
            }
            self.branch_total += len(merged)
            self.branch_covered += sum(1 for hits in merged.values() if hits > 0)
            return
        # Different branch sets cannot be matched with confidence: count each side's branches on their own.
        for side in (first, second):
            if side is not None:
                self.branch_total += len(side[1])
                self.branch_covered += sum(1 for hits in side[1].values() if hits > 0)

    def percent(self, kind):
        covered, total = (
            (self.line_covered, self.line_total)
            if kind == "line"
            else (self.branch_covered, self.branch_total)
        )
        if total == 0:
            plural = "branches" if kind == "branch" else "lines"
            raise CombineError(f"no {plural} in the combined coverage")
        return covered, total

    def summary(self):
        lines = [
            f"Combined lines: {self.line_covered} of {self.line_total}",
            f"Combined branches: {self.branch_covered} of {self.branch_total}",
        ]
        for name, (
            covered,
            total,
            branch_covered,
            branches,
        ) in self.platform_totals.items():
            lines.append(
                f"{name} alone (from the JSON): lines {covered} of {total}, branches {branch_covered} of {branches}"
            )
        lines.append(
            f"Methods only on Windows: {self.only_windows} ({self.only_windows_branches} branches); "
            f"only on Linux: {self.only_linux} ({self.only_linux_branches} branches)"
        )
        lines.append(
            f"Methods on both with different branch sets: {len(self.mismatched)}"
        )
        for (
            module,
            document,
            class_name,
            method_name,
        ), windows, linux, shared in self.mismatched:
            lines.append(
                f"  mismatch {module} {document} {class_name}::{method_name}: "
                f"Windows {windows} branches, Linux {linux}, shared {shared}"
            )
        return lines


def combine(windows_directory, linux_directory):
    """Combine the two platforms' coverlet JSON; raises CombineError on any defect, a commit mismatch or poor matching."""
    windows_commit = read_commit(windows_directory, "Windows")
    linux_commit = read_commit(linux_directory, "Linux")
    if windows_commit != linux_commit:
        raise CombineError(
            f"the Windows ({windows_commit[:12]}) and Linux ({linux_commit[:12]}) coverage are from different commits"
        )
    windows = load_platform(
        find_json(windows_directory, "Windows"), read_root(windows_directory, "Windows")
    )
    linux = load_platform(
        find_json(linux_directory, "Linux"), read_root(linux_directory, "Linux")
    )
    result = Combined(windows, linux)
    result.require_matching()
    return result
