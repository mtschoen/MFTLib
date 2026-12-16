import contextlib
import importlib.util
import io
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

TOOL = Path(__file__).with_name("coverage_floor.py").resolve()
SPECIFICATION = importlib.util.spec_from_file_location("coverage_floor", TOOL)
tool = importlib.util.module_from_spec(SPECIFICATION)
SPECIFICATION.loader.exec_module(tool)
TRACKED_FLOORS = Path(__file__).with_name("nightly-coverage-floors.json")

# Each figure and the artifact file that carries it.
COVERAGE_XML = Path("windows/MFTLib.Tests/coverage.xml")
NATIVE_XML = Path("windows/native-coverage.cobertura.xml")
LINUX_XML = Path("linux/managed/coverage.cobertura.xml")
SUMMARY = Path("linux/summary.txt")


def managed_xml(line, branch):
    return f'<coverage line-rate="{line}" branch-rate="{branch}"/>'


def native_xml(line):
    return (
        '<coverage><packages><package name="MFTLibNative" '
        f'line-rate="{line}" branch-rate="1"/></packages></coverage>'
    )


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


PASSING = {
    COVERAGE_XML: managed_xml("0.9695", "0.9338"),
    NATIVE_XML: native_xml("0.966"),
    LINUX_XML: managed_xml("0.9213", "0.9018"),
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
        files = {**PASSING, **{Path(key): value for key, value in replacements.items()}}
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

    def test_each_figure_below_its_threshold_fails_alone_naming_value_and_threshold(
        self,
    ):
        failing = {
            "Windows managed line": (COVERAGE_XML, managed_xml("0.7950", "0.9338")),
            "Windows managed branch": (COVERAGE_XML, managed_xml("0.9695", "0.7950")),
            "Windows native line": (NATIVE_XML, native_xml("0.795")),
            "Linux managed line": (LINUX_XML, managed_xml("0.7950", "0.9018")),
            "Linux managed branch": (LINUX_XML, managed_xml("0.9213", "0.7950")),
            "Linux native line": (SUMMARY, summary_text(lines=(159, 200))),
            "Linux native function": (SUMMARY, summary_text(functions=(159, 200))),
            "Linux native branch": (SUMMARY, summary_text(branches=(159, 200))),
        }
        self.assertEqual(set(tool.FIGURES), set(failing))
        for name, (path, content) in failing.items():
            with self.subTest(figure=name):
                self.write_artifacts(**{str(path): content})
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
        self.write_artifacts(**{str(LINUX_XML): managed_xml("0.80", "0.9018")})
        self.assertEqual((0, []), self.run_tool())
        # Shown truncated, never rounded up to the threshold it is below.
        self.write_artifacts(**{str(LINUX_XML): managed_xml("0.79999", "0.9018")})
        self.assertEqual(
            (1, ["Linux managed line: 79.99% is below its threshold 80%"]),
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
        cases = {
            "missing windows coverage": (COVERAGE_XML, None, "Windows managed"),
            "malformed xml": (COVERAGE_XML, "<coverage", "Windows managed"),
            "wrong root": (LINUX_XML, "<other/>", "Linux managed"),
            "missing rate attribute": (
                LINUX_XML,
                "<coverage branch-rate='1'/>",
                "Linux managed",
            ),
            "nan rate": (LINUX_XML, managed_xml("NaN", "0.9"), "Linux managed"),
            "text rate": (LINUX_XML, managed_xml("high", "0.9"), "Linux managed"),
            "rate above one": (LINUX_XML, managed_xml("1.01", "0.9"), "Linux managed"),
            "negative rate": (LINUX_XML, managed_xml("-0.5", "0.9"), "Linux managed"),
            "infinite rate": (
                LINUX_XML,
                managed_xml("Infinity", "0.9"),
                "Linux managed",
            ),
            "missing native report": (NATIVE_XML, None, "Windows native line"),
            "no native package": (
                NATIVE_XML,
                "<coverage><packages/></coverage>",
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

    def test_a_skipped_windows_run_checks_only_the_linux_figures(self):
        self.write_artifacts(**{str(COVERAGE_XML): None, str(NATIVE_XML): None})
        self.assertEqual((0, []), self.run_tool(windows_skipped=True))
        self.write_artifacts(**{str(SUMMARY): summary_text(lines=(10, 100))})
        self.assertEqual(
            (1, ["Linux native line: 10.00% is below its threshold 80%"]),
            self.run_tool(windows_skipped=True),
        )

    def test_a_missing_linux_artifact_fails_even_when_windows_is_skipped(self):
        self.write_artifacts(**{str(LINUX_XML): None, str(SUMMARY): None})
        status, lines = self.run_tool(windows_skipped=True)
        self.assertEqual(1, status)
        self.assertEqual(
            [
                "Linux managed line",
                "Linux managed branch",
                "Linux native line",
                "Linux native function",
                "Linux native branch",
            ],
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

    def test_the_tracked_floors_file_names_every_gated_figure_at_eighty_percent(self):
        floors = tool.load_floors(TRACKED_FLOORS)
        self.assertEqual(set(tool.FIGURES), set(floors))
        self.assertNotIn("Windows native branch", floors)
        for name, (threshold, recorded) in floors.items():
            with self.subTest(figure=name):
                self.assertEqual(80, threshold)
                self.assertGreaterEqual(recorded, threshold)

    def test_command_line_exits_nonzero_with_the_violation_on_standard_output(self):
        self.write_artifacts(**{str(LINUX_XML): managed_xml("0.5", "0.9018")})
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
            "Linux managed line: 50.00% is below its threshold 80%\n", result.stdout
        )
        self.assertIn("Linux managed line: 50.00% threshold 80% BELOW", result.stderr)


if __name__ == "__main__":
    unittest.main()
