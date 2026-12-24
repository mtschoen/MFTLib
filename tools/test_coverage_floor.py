import contextlib
import importlib.util
import io
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

import test_combine_coverage as fixtures

TOOL = Path(__file__).with_name("coverage_floor.py").resolve()
SPECIFICATION = importlib.util.spec_from_file_location("coverage_floor", TOOL)
tool = importlib.util.module_from_spec(SPECIFICATION)
SPECIFICATION.loader.exec_module(tool)
TRACKED_FLOORS = Path(__file__).with_name("nightly-coverage-floors.json")

# Each figure and the artifact file that carries it.
NATIVE_XML = Path("windows/native-coverage.cobertura.xml")
WINDOWS_JSON = Path("windows/MFTLib.Tests/coverage.json")
LINUX_JSON = Path("linux/managed/coverage.json")
WINDOWS_COMMIT = Path("windows/MFTLib.Tests/coverage-report/commit.txt")
LINUX_COMMIT = Path("linux/commit.txt")
WINDOWS_ROOT_FILE = Path("windows/MFTLib.Tests/coverage-report/checkout-root.txt")
LINUX_ROOT_FILE = Path("linux/checkout-root.txt")
SUMMARY = Path("linux/summary.txt")


def native_xml(covered, total=1000, rate="1"):
    """A native report with `covered` of `total` class lines hit and `rate` as the package `line-rate`."""
    lines = "".join(
        f'<line number="{number}" hits="{int(number <= covered)}"/>'
        for number in range(1, total + 1)
    )
    return (
        '<coverage><packages><package name="MFTLibNative" '
        f'line-rate="{rate}" branch-rate="1"><classes><class><lines>{lines}</lines>'
        "</class></classes></package></packages></coverage>"
    )


def coverlet_text(root, covered_lines, total_lines, covered_branches, total_branches):
    """One platform's coverlet JSON: one method with the given covered counts of lines and branches."""
    method = {
        "Lines": {
            str(line): int(line <= covered_lines) for line in range(1, total_lines + 1)
        },
        "Branches": [
            {
                "Line": 1,
                "Offset": ordinal,
                "EndOffset": ordinal + 1,
                "Path": 0,
                "Ordinal": ordinal,
                "Hits": int(ordinal < covered_branches),
            }
            for ordinal in range(total_branches)
        ],
    }
    return json.dumps({"Lib.dll": {root + "a.cs": {"C": {"C::M()": method}}}})


def summary_text(lines=(95, 100), functions=(96, 100), branches=(86, 100)):
    def row(kind, counts):
        covered, total = counts
        return f"{kind}: {covered * 100 / total:.1f}% ({covered} out of {total})\n"

    return (
        "GCC Code Coverage Report\nTOTAL 2337 2228 95%\n"
        + row("lines", lines)
        + row("functions", functions)
        + row("branches", branches)
    )


def passing():
    return {
        WINDOWS_JSON: coverlet_text(fixtures.WINDOWS_ROOT, 9, 10, 9, 10),
        LINUX_JSON: coverlet_text(fixtures.LINUX_ROOT, 0, 10, 0, 10),
        WINDOWS_COMMIT: fixtures.COMMIT,
        LINUX_COMMIT: fixtures.COMMIT,
        WINDOWS_ROOT_FILE: fixtures.RECORDED_ROOTS["windows"],
        LINUX_ROOT_FILE: fixtures.RECORDED_ROOTS["linux"],
        NATIVE_XML: native_xml(966),
        SUMMARY: summary_text(),
    }


class CoverageFloorTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.floors = self.root / "floors.json"
        self.write_floors()
        self.write_artifacts()

    def write_floors(self, **thresholds):
        figures = {
            name: {"threshold": thresholds.get(name, 80), "recorded": 90}
            for name in tool.FIGURES
        }
        self.floors.write_text(json.dumps(figures), encoding="utf-8")

    def write_artifacts(self, **replacements):
        files = {
            **passing(),
            **{Path(key): value for key, value in replacements.items()},
        }
        for relative, content in files.items():
            path = self.root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            if content is None:
                path.unlink(missing_ok=True)
            else:
                path.write_text(content, encoding="utf-8")

    def run_tool(self, windows_skipped=False):
        arguments = ["--floors", str(self.floors)]
        arguments += (
            ["--windows-skipped"]
            if windows_skipped
            else ["--windows-artifact", str(self.root / "windows")]
        )
        arguments += ["--linux-artifact", str(self.root / "linux")]
        output = io.StringIO()
        with (
            contextlib.redirect_stdout(output),
            contextlib.redirect_stderr(io.StringIO()),
        ):
            status = tool.main(arguments)
        return status, output.getvalue().splitlines()

    def test_every_figure_at_or_above_its_threshold_passes(self):
        self.assertEqual((0, []), self.run_tool())

    def test_windows_native_line_is_counted_from_class_lines_not_line_rate(self):
        # An older collector writes `line-rate` from the method lines; the class lines are the same either way.
        self.write_floors(**{"Windows native line": 98})
        for covered, rate, expected in ((991, "0.964", 0), (964, "0.991", 1)):
            with self.subTest(covered=covered, rate=rate):
                self.write_artifacts(**{str(NATIVE_XML): native_xml(covered, rate=rate)})
                self.assertEqual(expected, self.run_tool()[0])

    def combined(self, lines, branches, commit=None):
        """Write Windows and Linux JSON whose combined figures are `lines` and `branches` as (covered, total)."""
        self.write_artifacts(
            **{
                str(WINDOWS_JSON): coverlet_text(
                    fixtures.WINDOWS_ROOT, *lines, *branches
                ),
                str(LINUX_JSON): coverlet_text(
                    fixtures.LINUX_ROOT, 0, lines[1], 0, branches[1]
                ),
            }
        )

    def test_each_figure_below_its_threshold_fails_alone_naming_value_and_threshold(
        self,
    ):
        failing = {
            "Combined managed line": lambda: self.combined((159, 200), (9, 10)),
            "Combined managed branch": lambda: self.combined((9, 10), (159, 200)),
            "Windows native line": lambda: self.write_artifacts(
                **{str(NATIVE_XML): native_xml(795)}
            ),
            "Linux native line": lambda: self.write_artifacts(
                **{str(SUMMARY): summary_text(lines=(159, 200))}
            ),
            "Linux native function": lambda: self.write_artifacts(
                **{str(SUMMARY): summary_text(functions=(159, 200))}
            ),
            "Linux native branch": lambda: self.write_artifacts(
                **{str(SUMMARY): summary_text(branches=(159, 200))}
            ),
        }
        self.assertEqual(set(tool.FIGURES), set(failing))
        for name, arrange in failing.items():
            with self.subTest(figure=name):
                arrange()
                self.assertEqual(
                    (1, [f"{name}: 79.50% is below its threshold 80%"]),
                    self.run_tool(),
                )
                self.write_artifacts()

    def test_a_value_exactly_at_its_threshold_passes_and_just_under_fails(self):
        self.write_artifacts(**{str(SUMMARY): summary_text(branches=(4, 5))})
        self.assertEqual((0, []), self.run_tool())
        self.write_artifacts(**{str(SUMMARY): summary_text(branches=(3999, 5000))})
        self.assertEqual(
            (1, ["Linux native branch: 79.98% is below its threshold 80%"]),
            self.run_tool(),
        )
        self.write_artifacts()
        self.combined((4, 5), (4, 5))
        self.assertEqual((0, []), self.run_tool())
        # Shown truncated, never rounded up to the threshold it is below.
        self.combined((7999, 10000), (4, 5))
        self.assertEqual(
            (1, ["Combined managed line: 79.99% is below its threshold 80%"]),
            self.run_tool(),
        )

    def test_the_combined_figure_counts_what_either_platform_ran(self):
        windows = coverlet_text(fixtures.WINDOWS_ROOT, 5, 10, 5, 10)
        linux = json.loads(coverlet_text(fixtures.LINUX_ROOT, 0, 10, 0, 10))
        method = linux["Lib.dll"][fixtures.LINUX_ROOT + "a.cs"]["C"]["C::M()"]
        for line in range(6, 11):
            method["Lines"][str(line)] = 1
        for branch in method["Branches"][5:]:
            branch["Hits"] = 1
        self.write_artifacts(
            **{str(WINDOWS_JSON): windows, str(LINUX_JSON): json.dumps(linux)}
        )
        self.write_floors(
            **{"Combined managed line": 100, "Combined managed branch": 100}
        )
        self.assertEqual((0, []), self.run_tool())
        self.combined((5, 10), (5, 10))
        self.write_floors(
            **{"Combined managed line": 51, "Combined managed branch": 50}
        )
        self.assertEqual(
            (1, ["Combined managed line: 50.00% is below its threshold 51%"]),
            self.run_tool(),
        )

    def test_each_figure_has_its_own_threshold_that_can_be_raised_alone(self):
        self.write_floors(**{"Linux native function": 97})
        self.assertEqual(
            (1, ["Linux native function: 96.00% is below its threshold 97%"]),
            self.run_tool(),
        )
        self.write_floors(**{"Windows native line": 96.6})
        self.assertEqual((0, []), self.run_tool())

    def test_missing_unreadable_or_non_numeric_figures_fail_closed(self):
        windows_text = coverlet_text(fixtures.WINDOWS_ROOT, 9, 10, 9, 10)
        cases = {
            "missing windows json": (WINDOWS_JSON, None, "Combined managed"),
            "windows not json": (WINDOWS_JSON, "{", "Combined managed"),
            "windows empty object": (WINDOWS_JSON, "{}", "Combined managed"),
            "linux lines are text": (
                LINUX_JSON,
                windows_text.replace('"Hits": 1', '"Hits": "x"').replace(
                    '": 1', '": "x"'
                ),
                "Combined managed",
            ),
            "missing linux json": (LINUX_JSON, None, "Combined managed"),
            "missing windows commit": (WINDOWS_COMMIT, None, "Combined managed"),
            "different commits": (
                LINUX_COMMIT,
                fixtures.OTHER_COMMIT,
                "Combined managed",
            ),
            "missing native report": (NATIVE_XML, None, "Windows native line"),
            "no native package": (
                NATIVE_XML,
                "<coverage><packages/></coverage>",
                "Windows native line",
            ),
            "no native class lines": (
                NATIVE_XML,
                native_xml(0, total=0),
                "Windows native line",
            ),
            "native hits are text": (
                NATIVE_XML,
                native_xml(1, total=1).replace('hits="1"', 'hits="many"'),
                "Windows native line",
            ),
            "native hits are missing": (
                NATIVE_XML,
                native_xml(1, total=1).replace(' hits="1"', ""),
                "Windows native line",
            ),
            "missing summary": (SUMMARY, None, "Linux native"),
            "empty summary": (SUMMARY, "", "Linux native"),
            "zero total": (
                SUMMARY,
                summary_text(lines=(0, 1)).replace("1)", "0)", 1),
                "Linux native",
            ),
            "duplicate summary": (
                SUMMARY,
                summary_text() + "branches: 1.0% (1 out of 100)\n",
                "Linux native branch",
            ),
        }
        for label, (path, content, prefix) in cases.items():
            with self.subTest(case=label):
                self.write_artifacts(**{str(path): content})
                status, lines = self.run_tool()
                self.assertEqual(1, status)
                self.assertTrue(lines)
                for line in lines:
                    self.assertTrue(line.startswith(prefix), line)
                    self.assertIn("unavailable", line)
                    self.assertTrue(line.endswith("threshold 80%"), line)
                self.write_artifacts()

    def test_a_missing_report_names_the_file_in_the_failure(self):
        self.write_artifacts(**{str(LINUX_JSON): None})
        status, lines = self.run_tool()
        self.assertEqual(1, status)
        self.assertIn("Linux", lines[0])
        self.assertIn("coverlet JSON", lines[0])

    def test_reports_that_share_no_methods_fail_the_combined_figures_instead_of_passing(
        self,
    ):
        linux = json.loads(passing()[LINUX_JSON])
        documents = linux["Lib.dll"]
        documents[fixtures.LINUX_ROOT + "other.cs"] = documents.pop(
            fixtures.LINUX_ROOT + "a.cs"
        )
        self.write_artifacts(**{str(LINUX_JSON): json.dumps(linux)})
        status, lines = self.run_tool()
        self.assertEqual(1, status)
        self.assertEqual(
            ["Combined managed line", "Combined managed branch"],
            [line.split(":")[0] for line in lines],
        )
        self.assertIn("only 0 of 1 methods exist on both platforms", lines[0])

    def test_a_report_without_branches_ends_as_a_failure_line_not_a_traceback(self):
        self.write_artifacts(
            **{
                str(WINDOWS_JSON): coverlet_text(fixtures.WINDOWS_ROOT, 9, 10, 0, 0),
                str(LINUX_JSON): coverlet_text(fixtures.LINUX_ROOT, 0, 10, 0, 0),
            }
        )
        self.assertEqual(
            (
                1,
                [
                    (
                        "Combined managed branch: unavailable "
                        "(no branches in the combined coverage), threshold 80%"
                    )
                ],
            ),
            self.run_tool(),
        )

    def test_unreadable_text_files_end_as_failure_lines(self):
        for path, prefix in (
            (SUMMARY, "Linux native"),
            (LINUX_COMMIT, "Combined managed"),
            (LINUX_ROOT_FILE, "Combined managed"),
        ):
            with self.subTest(file=path.name):
                (self.root / path).write_bytes(b"\xff\xfe\x00\xff")
                status, lines = self.run_tool()
                self.assertEqual(1, status)
                self.assertTrue(lines)
                for line in lines:
                    self.assertTrue(line.startswith(prefix), line)
                    self.assertIn("unavailable", line)
                self.write_artifacts()

    def test_a_skipped_windows_run_gates_no_combined_figure_and_says_so(self):
        self.write_artifacts(
            **{
                str(WINDOWS_JSON): None,
                str(WINDOWS_COMMIT): None,
                str(NATIVE_XML): None,
            }
        )
        output = io.StringIO()
        errors = io.StringIO()
        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(errors):
            status = tool.main(
                [
                    "--floors",
                    str(self.floors),
                    "--windows-skipped",
                    "--linux-artifact",
                    str(self.root / "linux"),
                ]
            )
        self.assertEqual((0, ""), (status, output.getvalue()))
        self.assertIn(
            "Combined managed figures: not measured, the Windows run was skipped",
            errors.getvalue(),
        )
        self.assertNotIn("Combined managed line:", errors.getvalue())
        self.write_artifacts(**{str(SUMMARY): summary_text(lines=(10, 100))})
        self.assertEqual(
            (1, ["Linux native line: 10.00% is below its threshold 80%"]),
            self.run_tool(windows_skipped=True),
        )

    def test_a_skipped_windows_run_never_falls_back_to_the_linux_figure(self):
        self.combined((1, 10), (1, 10))
        self.assertEqual((0, []), self.run_tool(windows_skipped=True))

    def test_a_missing_linux_artifact_fails_even_when_windows_is_skipped(self):
        self.write_artifacts(**{str(LINUX_JSON): None, str(SUMMARY): None})
        status, lines = self.run_tool(windows_skipped=True)
        self.assertEqual(1, status)
        self.assertEqual(
            ["Linux native line", "Linux native function", "Linux native branch"],
            [line.split(":")[0] for line in lines],
        )

    def test_a_defective_floors_file_fails_closed(self):
        valid = {name: {"threshold": 80, "recorded": 90} for name in tool.FIGURES}
        without_figure = {k: v for k, v in valid.items() if k != "Linux native branch"}
        cases = {
            "not json": "{",
            "not an object": "[]",
            "missing figure": json.dumps(without_figure),
            "extra figure": json.dumps(
                {**valid, "Windows native branch": valid["Linux native line"]}
            ),
            "string threshold": json.dumps(
                {**valid, "Linux native line": {"threshold": "80", "recorded": 90}}
            ),
            "boolean threshold": json.dumps(
                {**valid, "Linux native line": {"threshold": True, "recorded": 90}}
            ),
            "threshold above 100": json.dumps(
                {**valid, "Linux native line": {"threshold": 101, "recorded": 90}}
            ),
            "negative recorded": json.dumps(
                {**valid, "Linux native line": {"threshold": 80, "recorded": -1}}
            ),
            "missing recorded": json.dumps(
                {**valid, "Linux native line": {"threshold": 80}}
            ),
            "bare number": json.dumps({**valid, "Linux native line": 80}),
        }
        for label, text in cases.items():
            with self.subTest(case=label):
                self.floors.write_text(text, encoding="utf-8")
                status, lines = self.run_tool()
                self.assertEqual(1, status)
                self.assertEqual(1, len(lines))
                self.assertTrue(lines[0].startswith("coverage floors:"), lines[0])
        self.floors.unlink()
        self.assertEqual(1, self.run_tool()[0])

    def test_the_tracked_floors_file_names_every_gated_figure_at_eighty_percent_or_more(self):
        floors = tool.load_floors(TRACKED_FLOORS)
        self.assertEqual(set(tool.FIGURES), set(floors))
        self.assertNotIn("Windows native branch", floors)
        for name, (threshold, recorded) in floors.items():
            with self.subTest(figure=name):
                self.assertGreaterEqual(threshold, 80)
                self.assertGreaterEqual(recorded, threshold)

    def test_command_line_exits_nonzero_with_the_violation_on_standard_output(self):
        self.write_artifacts(**{str(SUMMARY): summary_text(branches=(50, 100))})
        result = subprocess.run(
            [
                sys.executable,
                "-B",
                str(TOOL),
                "--floors",
                str(self.floors),
                "--windows-skipped",
                "--linux-artifact",
                str(self.root / "linux"),
            ],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(1, result.returncode)
        self.assertEqual(
            "Linux native branch: 50.00% is below its threshold 80%\n", result.stdout
        )
        self.assertIn("Linux native branch: 50.00% threshold 80% BELOW", result.stderr)


if __name__ == "__main__":
    unittest.main()
