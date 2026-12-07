import contextlib
import importlib.util
import io
import tempfile
import unittest
from pathlib import Path

TOOL = Path(__file__).with_name("coverage_decrease.py").resolve()
SPECIFICATION = importlib.util.spec_from_file_location("coverage_decrease", TOOL)
tool = importlib.util.module_from_spec(SPECIFICATION)
SPECIFICATION.loader.exec_module(tool)


def report(windows=("96.95", "93.24"), linux=("92.01", "89.96"), native="95.1"):
    """A report shaped like tools/generate_test_report.py output; None leaves a section's coverage out."""
    table = (
        "| Test project | Total | Passed | Failed | Skipped |\n"
        "| --- | ---: | ---: | ---: | ---: |\n"
        "| mftlib.tests | 10 | 10 | 0 | 0 |\n\n"
    )
    managed = "| Managed coverage | Line | Branch |\n| --- | ---: | ---: |\n"
    text = "# Test report: generated on main by CI; must not be edited in a pull request\n\n"
    if windows is None:
        text += "## Windows unelevated\n\nWindows did not run.\n\n"
    else:
        text += f"## Windows unelevated\n\n{table}{managed}| coverage.xml | {windows[0]}% | {windows[1]}% |\n\n"
    text += f"## Linux\n\n{table}{managed}| coverage.cobertura.xml | {linux[0]}% | {linux[1]}% |\n\n"
    if native is not None:
        text += f"Native coverage: lines: {native}% (2188 out of 2301)\n\n"
    return text + "Full TRX and coverage reports are retained as CI artifacts.\n"


class CoverageDecreaseTests(unittest.TestCase):
    def test_reads_every_measurement_of_a_generated_report(self):
        self.assertEqual(
            {
                ("Windows unelevated", "managed line"): tool.Decimal("96.95"),
                ("Windows unelevated", "managed branch"): tool.Decimal("93.24"),
                ("Linux", "managed line"): tool.Decimal("92.01"),
                ("Linux", "managed branch"): tool.Decimal("89.96"),
                ("Linux", "native line"): tool.Decimal("95.1"),
            },
            tool.measurements(report()),
        )

    def test_identical_and_higher_measurements_report_nothing(self):
        self.assertEqual([], tool.decreases(report(), report()))
        self.assertEqual(
            [],
            tool.decreases(report(), report(windows=("97.00", "93.24"), native="95.2")),
        )

    def test_any_decrease_is_reported_per_platform_and_measure(self):
        self.assertEqual(
            [
                "Linux managed branch: 89.96% -> 89.95% (-0.01)",
                "Linux native line: 95.1% -> 94.0% (-1.1)",
                "Windows unelevated managed line: 96.95% -> 96.90% (-0.05)",
            ],
            tool.decreases(
                report(),
                report(
                    windows=("96.90", "93.30"), linux=("92.01", "89.95"), native="94.0"
                ),
            ),
        )

    def test_a_measurement_missing_from_either_report_is_not_compared(self):
        self.assertEqual(
            [], tool.decreases(report(windows=None), report(windows=("1.00", "1.00")))
        )
        self.assertEqual(
            [], tool.decreases(report(), report(windows=None, native=None))
        )
        self.assertEqual([], tool.decreases("", report()))

    def test_command_line_prints_one_decrease_per_line(self):
        with tempfile.TemporaryDirectory() as directory:
            previous = Path(directory, "previous.md")
            current = Path(directory, "current.md")
            previous.write_text(report(), encoding="utf-8")
            current.write_text(report(linux=("91.00", "89.00")), encoding="utf-8")
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                tool.main(["--previous", str(previous), "--current", str(current)])
            self.assertEqual(
                "Linux managed branch: 89.96% -> 89.00% (-0.96)\nLinux managed line: 92.01% -> 91.00% (-1.01)\n",
                output.getvalue(),
            )

    def test_command_line_rejects_a_missing_report(self):
        with tempfile.TemporaryDirectory() as directory:
            with (
                contextlib.redirect_stderr(io.StringIO()),
                self.assertRaises(SystemExit) as exit_context,
            ):
                tool.main(
                    [
                        "--previous",
                        str(Path(directory, "absent.md")),
                        "--current",
                        str(Path(directory, "x.md")),
                    ]
                )
            self.assertEqual(1, exit_context.exception.code)


if __name__ == "__main__":
    unittest.main()
