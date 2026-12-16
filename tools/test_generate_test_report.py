import contextlib
import importlib.util
import io
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

import test_combine_coverage as fixtures

GENERATOR = Path(__file__).with_name("generate_test_report.py").resolve()
SPECIFICATION = importlib.util.spec_from_file_location(
    "generate_test_report", GENERATOR
)
generator = importlib.util.module_from_spec(SPECIFICATION)
SPECIFICATION.loader.exec_module(generator)
COMMIT = "0123456789abcdef0123456789abcdef01234567"
HEADER = (
    "# Test report: generated on main by CI; must not be edited in a pull request\n\n"
    f"Source commit: {COMMIT}\nWorkflow run: 42\n"
    "Generated at: 2026-10-24T12:34:56Z (workflow run creation time).\n\n"
)
TEST_TABLE = (
    "| Test project | Total | Passed | Failed | Skipped |\n"
    "| --- | ---: | ---: | ---: | ---: |\n"
    "| MFTLib.Tests | 12 | 9 | 1 | 2 |\n\n"
    "| Managed coverage | Line | Branch |\n| --- | ---: | ---: |\n"
)
WINDOWS_SECTION = (
    "## Windows unelevated\n\n" + TEST_TABLE + "| coverage.xml | 97.35% | 93.92% |\n\n"
)
LINUX_SECTION = (
    "## Linux\n\n" + TEST_TABLE + "| coverage.cobertura.xml | 92.76% | 90.68% |\n\n"
)
NATIVE = "Native coverage: lines: 81.2% (812 out of 1000)\n\n"
COMBINED = (
    "## Combined\n\n| Managed coverage | Line | Branch |\n| --- | ---: | ---: |\n"
    "| coverage.json | 100.00% | 75.00% |\n\n"
    "Combined counts: lines 3 out of 3; branches 3 out of 4.\n\n"
)
COMBINED_SKIPPED = "## Combined\n\nCombined managed figures: not measured, the Windows run was skipped.\n\n"
FOOTER = "Full TRX and coverage reports are retained as CI artifacts.\n"


def test_results(passed=9, failed=1, skipped=2):
    outcomes = "".join(
        f'<UnitTestResult outcome="{outcome}"/>' * count
        for outcome, count in (
            ("Passed", passed),
            ("Failed", failed),
            ("NotExecuted", skipped),
        )
    )
    return (
        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
        '<TestDefinitions><UnitTest storage="build\\MFTLib.Tests.dll">'
        '<TestMethod codeBase="AnotherName.dll"/></UnitTest></TestDefinitions>'
        f'<Results>{outcomes}</Results><ResultSummary><Counters total="{passed + failed + skipped}" '
        f'passed="{passed}" failed="{failed}" notExecuted="0"/></ResultSummary></TestRun>'
    )


class GenerateTestReportTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.windows = self.root / "windows"
        self.linux = self.root / "linux"
        self.windows_report = self.windows / "coverage-report"
        self.windows_report.mkdir(parents=True)
        (self.linux / "managed").mkdir(parents=True)
        for artifact in (self.windows_report, self.linux):
            (artifact / "commit.txt").write_text(COMMIT + "\n", encoding="utf-8-sig")
        (self.windows_report / "non-admin.trx").write_text(
            test_results(), encoding="utf-8"
        )
        (self.windows / "coverage.xml").write_text(
            '<coverage line-rate="0.9735" branch-rate="0.9392"/>', encoding="utf-8"
        )
        self.linux_results = self.linux / "managed.trx"
        self.linux_results.write_text(test_results(), encoding="utf-8")
        self.linux_coverage = self.linux / "managed/coverage.cobertura.xml"
        self.linux_coverage.write_text(
            '<coverage line-rate="0.9276" branch-rate="0.9068"/>', encoding="utf-8"
        )
        self.native = self.linux / "summary.txt"
        self.native.write_text(
            "ignored\r\nlines: 81.2% (812 out of 1000)\r\n", encoding="utf-8"
        )
        windows_methods, linux_methods = fixtures.pair(
            {"M()": fixtures.method({1: 1, 2: 0}, [1, 1, 0, 0])},
            {"M()": fixtures.method({1: 0, 2: 1}, [0, 1, 1, 0])},
        )
        fixtures.write_platform(
            self.root,
            "windows",
            fixtures.report(fixtures.WINDOWS_ROOT, windows_methods, separator="\\"),
            commit=COMMIT,
        )
        fixtures.write_platform(
            self.root,
            "linux",
            fixtures.report(fixtures.LINUX_ROOT, linux_methods),
            commit=COMMIT,
        )
        # The nightly artifact has one commit.txt per platform: the one beside the TRX files.
        (self.windows / "MFTLib.Tests/coverage-report/commit.txt").unlink()
        (self.windows / "MFTLib.Tests/coverage-report/checkout-root.txt").replace(
            self.windows_report / "checkout-root.txt"
        )
        self.output = self.root / "report.md"

    def generate(self, windows_skipped=False, **provenance):
        options = {
            "commit": COMMIT,
            "run-id": "42",
            "generated-at": "2026-10-24T14:34:56.123+02:00",
        }
        options.update(provenance)
        arguments = (
            ["--windows-skipped"]
            if windows_skipped
            else ["--windows-artifact", str(self.windows)]
        )
        for option, value in options.items():
            arguments.extend((f"--{option}", value))
        command = [
            *arguments,
            "--linux-artifact",
            str(self.linux),
            "--output-path",
            str(self.output),
        ]
        return self.run_in_process(command)

    def run_in_process(self, command):
        stderr = io.StringIO()
        returncode = 0
        with contextlib.redirect_stderr(stderr):
            try:
                generator.main(command)
            except SystemExit as error:
                returncode = error.code
        return subprocess.CompletedProcess(command, returncode, "", stderr.getvalue())

    def assert_report(self, expected, **options):
        result = self.generate(**options)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.output.read_bytes(), expected.encode("utf-8"))

    def assert_rejected(self, message, **options):
        result = self.generate(**options)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(message, result.stderr)
        self.assertFalse(self.output.exists())

    def test_command_line_runs_as_a_process(self):
        result = subprocess.run(
            [
                sys.executable,
                str(GENERATOR),
                "--windows-skipped",
                "--linux-artifact",
                str(self.linux),
                "--commit",
                COMMIT,
                "--run-id",
                "42",
                "--generated-at",
                "2026-10-24T14:34:56.123+02:00",
                "--output-path",
                str(self.output),
            ],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("Windows did not run.", self.output.read_text(encoding="utf-8"))
        rejected = subprocess.run(
            [sys.executable, str(GENERATOR), "--windows-skipped"],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(rejected.returncode, 2)

    def test_both_artifacts_match_original_markdown(self):
        self.assert_report(
            HEADER + WINDOWS_SECTION + LINUX_SECTION + NATIVE + COMBINED + FOOTER
        )

    def test_extra_companion_trx_files_are_ignored(self):
        companion = test_results(passed=23, failed=0, skipped=0)
        (self.windows_report / "query-instrumentation.trx").write_text(
            companion, encoding="utf-8"
        )
        (self.linux / "query-instrumentation.trx").write_text(
            companion, encoding="utf-8"
        )
        self.assert_report(
            HEADER + WINDOWS_SECTION + LINUX_SECTION + NATIVE + COMBINED + FOOTER
        )

    def test_skipped_windows_leaves_linux_report(self):
        self.assert_report(
            HEADER
            + "## Windows unelevated\n\nWindows did not run.\n\n"
            + LINUX_SECTION
            + NATIVE
            + COMBINED_SKIPPED
            + FOOTER,
            windows_skipped=True,
        )

    def test_native_functions_and_branches_follow_the_native_lines(self):
        self.native.write_text(
            "lines: 81.2% (812 out of 1000)\nfunctions: 90.0% (9 out of 10)\n"
            "branches: 70.5% (141 out of 200)\n",
            encoding="utf-8",
        )
        self.assert_report(
            HEADER
            + WINDOWS_SECTION
            + LINUX_SECTION
            + NATIVE.rstrip("\n")
            + "\nNative coverage: functions: 90.0% (9 out of 10)\n"
            "Native coverage: branches: 70.5% (141 out of 200)\n\n" + COMBINED + FOOTER
        )

    def test_windows_native_lines_follow_the_windows_managed_coverage(self):
        (self.root / "native-coverage.cobertura.xml").write_text(
            '<coverage><packages><package name="Other" line-rate="0.1"/>'
            '<package name="MFTLibNative" line-rate="0.966" branch-rate="1"><classes>'
            '<class><methods><method name="parse"><lines><line number="1" hits="3"/>'
            '<line number="2" hits="0"/><line number="3" hits="1"/></lines></method>'
            '</methods><lines><line number="1" hits="3"/><line number="2" hits="0"/>'
            '<line number="3" hits="1"/></lines></class></classes></package>'
            "</packages></coverage>",
            encoding="utf-8",
        )
        self.assert_report(
            HEADER
            + WINDOWS_SECTION
            + "Native coverage: lines: 96.60% (2 out of 3)\n\n"
            + LINUX_SECTION
            + NATIVE
            + COMBINED
            + FOOTER
        )

    def test_windows_native_report_needs_exactly_one_native_package(self):
        for content in (
            "<coverage><packages/></coverage>",
            (
                '<coverage><packages><package name="MFTLibNative" line-rate="0.5"/>'
                '<package name="MFTLibNative" line-rate="0.5"/></packages></coverage>'
            ),
            (
                '<coverage><packages><package name="MFTLibNative" line-rate="2"/>'
                "</packages></coverage>"
            ),
        ):
            with self.subTest(content=content):
                (self.root / "native-coverage.cobertura.xml").write_text(
                    content, encoding="utf-8"
                )
                self.assert_rejected("")

    def test_the_combined_section_needs_both_platforms_from_one_commit(self):
        for path, content, message in (
            (
                self.windows / "MFTLib.Tests/coverage.json",
                None,
                "Combined managed coverage",
            ),
            (self.linux / "managed/coverage.json", "{", "coverage.json"),
        ):
            with self.subTest(path=str(path)):
                original = path.read_bytes()
                if content is None:
                    path.unlink()
                else:
                    path.write_text(content, encoding="utf-8")
                self.assert_rejected(message)
                path.write_bytes(original)

    def test_native_section_is_optional(self):
        self.native.unlink()
        self.assert_report(HEADER + WINDOWS_SECTION + LINUX_SECTION + COMBINED + FOOTER)

    def test_coverage_midpoint_matches_dotnet_decimal_formatting(self):
        self.linux_coverage.write_text(
            '<coverage line-rate="0.92665" branch-rate="0.9068"/>', encoding="utf-8"
        )
        self.assert_report(
            HEADER
            + WINDOWS_SECTION
            + LINUX_SECTION.replace("92.76%", "92.67%")
            + NATIVE
            + COMBINED
            + FOOTER
        )

    def test_artifact_markers_must_be_unique_and_current(self):
        marker = self.windows_report / "commit.txt"
        for content in (None, "0" * 40, COMMIT):
            with self.subTest(content=content):
                if content is None:
                    marker.unlink()
                else:
                    marker.write_text(content, encoding="utf-8")
                if content == COMMIT:
                    (self.windows / "commit.txt").write_text(COMMIT, encoding="utf-8")
                self.assert_rejected("Windows artifact source commit mismatch")

    def test_missing_windows_coverage_is_not_a_skip(self):
        (self.windows / "coverage.xml").unlink()
        self.assert_rejected("coverage.xml")

    def test_artifact_linux_coverage_is_required_even_when_windows_is_skipped(self):
        self.linux_coverage.unlink()
        self.assert_rejected("coverage.cobertura.xml", windows_skipped=True)

    def test_invalid_artifact_contents_are_rejected(self):
        valid_results = test_results()
        for path, content, message in (
            (self.linux_results, "<TestRun/>", "TRX Counters"),
            (
                self.linux_results,
                valid_results.replace('total="12"', 'total="bad"'),
                "TRX counter",
            ),
            (
                self.linux_results,
                valid_results.replace('passed="9"', 'passed="8"'),
                "reconcile",
            ),
            (
                self.linux_results,
                valid_results.replace('failed="1"', 'failed="0"'),
                "reconcile",
            ),
            (
                self.linux_results,
                valid_results.replace('outcome="Failed"', 'outcome="Timeout"'),
                "outcome",
            ),
            (self.linux_coverage, "<broken", "unclosed token"),
            (self.linux_coverage, "<coverage/>", "Cobertura rate"),
            (
                self.linux_coverage,
                '<coverage line-rate="1.01" branch-rate="0"/>',
                "Cobertura rate",
            ),
            (
                self.linux_coverage,
                '<coverage line-rate="NaN" branch-rate="0"/>',
                "Cobertura rate",
            ),
            (self.native, "no line measurement", "native line coverage"),
            (
                self.native,
                "lines: 80% (8 out of 10)\nfunctions: 1% (1 out of 10)\nfunctions: 2% (2 out of 10)",
                "native line coverage",
            ),
            (
                self.native,
                "lines: 80% (8 out of 10)\nlines: 90% (9 out of 10)",
                "native line coverage",
            ),
        ):
            with self.subTest(content=content[:100]):
                original = path.read_bytes()
                path.write_text(content, encoding="utf-8")
                self.assert_rejected(message)
                path.write_bytes(original)

    def test_invalid_provenance_is_rejected(self):
        for option, value, message in (
            ("commit", "invalid", "source commit SHA"),
            ("run-id", "run-42", "workflow run id"),
            ("generated-at", "2026-10-24T14:34:56", "explicit offset"),
        ):
            with self.subTest(option=option):
                self.assert_rejected(message, **{option: value})


if __name__ == "__main__":
    unittest.main()
