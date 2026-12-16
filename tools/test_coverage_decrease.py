import contextlib
import importlib.util
import io
import json
import tempfile
import unittest
from decimal import Decimal
from pathlib import Path

TOOL = Path(__file__).with_name("coverage_decrease.py").resolve()
SPECIFICATION = importlib.util.spec_from_file_location("coverage_decrease", TOOL)
tool = importlib.util.module_from_spec(SPECIFICATION)
SPECIFICATION.loader.exec_module(tool)


def native_text(kind, figure):
    """A native line: a percentage string prints without counts, a (covered, total) pair with them."""
    if isinstance(figure, tuple):
        covered, total = figure
        return f"Native coverage: {kind}: {covered * 100 / total:.1f}% ({covered} out of {total})\n\n"
    return f"Native coverage: {kind}: {figure}%\n\n"


def report(
    windows=("96.95", "93.24"),
    linux=("92.01", "89.96"),
    native=(2224, 2338),
    windows_native=None,
    linux_native=None,
):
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
        if windows_native is not None:
            text += native_text("lines", windows_native)
    text += f"## Linux\n\n{table}{managed}| coverage.cobertura.xml | {linux[0]}% | {linux[1]}% |\n\n"
    if native is not None:
        text += native_text("lines", native)
    for kind, value in (linux_native or {}).items():
        text += native_text(kind, value)
    return text + "Full TRX and coverage reports are retained as CI artifacts.\n"


def recorded_file():
    """Recorded figures shaped like tools/nightly-coverage-floors.json."""
    recorded = {
        "Windows managed line": "96.95",
        "Windows managed branch": "93.24",
        "Windows native line": "96.6",
        "Linux managed line": "92.01",
        "Linux managed branch": "89.96",
        "Linux native line": "95.1",
        "Linux native function": "96.4",
        "Linux native branch": "86.6",
    }
    return json.dumps(
        {
            name: {"threshold": 80, "recorded": float(value)}
            for name, value in recorded.items()
        }
    )


class CoverageDecreaseTests(unittest.TestCase):
    def test_reads_every_measurement_of_a_generated_report(self):
        self.assertEqual(
            {
                ("Windows unelevated", "managed line"): Decimal("96.95"),
                ("Windows unelevated", "managed branch"): Decimal("93.24"),
                ("Linux", "managed line"): Decimal("92.01"),
                ("Linux", "managed branch"): Decimal("89.96"),
                ("Linux", "native line"): Decimal(2224) * 100 / 2338,
            },
            tool.measurements(report()),
        )

    def test_reads_the_native_figures_of_both_platforms(self):
        figures = tool.measurements(
            report(
                windows_native="96.60",
                linux_native={"functions": "96.4", "branches": "86.6"},
            )
        )
        self.assertEqual(
            Decimal("96.60"), figures[("Windows unelevated", "native line")]
        )
        self.assertEqual(Decimal("96.4"), figures[("Linux", "native function")])
        self.assertEqual(Decimal("86.6"), figures[("Linux", "native branch")])

    def test_native_figures_with_counts_are_compared_from_the_counts(self):
        figures = tool.measurements(report(native=(2230, 2338)))
        self.assertEqual(Decimal(2230) * 100 / 2338, figures[("Linux", "native line")])

    def test_one_line_flipping_is_not_a_reported_drop_but_a_tenth_is(self):
        # 2230/2338 prints 95.4%, 2229/2338 prints 95.3%: the printed figures differ by exactly 0.1.
        self.assertEqual(
            [], tool.decreases(report(native=(2230, 2338)), report(native=(2229, 2338)))
        )
        self.assertEqual(
            ["Linux native line: 95.38% -> 95.00% (-0.38)"],
            tool.decreases(report(native=(2230, 2338)), report(native=(2221, 2338))),
        )
        self.assertEqual(
            ["Windows unelevated native line: 96.63% -> 96.52% (-0.11)"],
            tool.decreases(
                report(windows_native=(2751, 2847)),
                report(windows_native=(2748, 2847)),
            ),
        )

    def test_a_report_with_counts_and_one_without_compare_by_the_figure_each_has(self):
        self.assertEqual(
            [], tool.decreases(report(native="95.4"), report(native=(2229, 2338)))
        )
        self.assertEqual(
            ["Linux native line: 95.4% -> 95.00% (-0.40)"],
            tool.decreases(report(native="95.4"), report(native=(2221, 2338))),
        )
        self.assertEqual(
            ["Linux native line: 95.38% -> 95.2% (-0.18)"],
            tool.decreases(report(native=(2230, 2338)), report(native="95.2")),
        )

    def test_identical_and_higher_measurements_report_nothing(self):
        self.assertEqual([], tool.decreases(report(), report()))
        self.assertEqual(
            [],
            tool.decreases(report(), report(windows=("97.00", "93.24"), native="95.2")),
        )

    def test_a_decrease_of_a_tenth_or_more_is_reported_per_platform_and_measure(self):
        self.assertEqual(
            [
                "Linux managed branch: 89.96% -> 89.80% (-0.16)",
                "Linux native line: 95.12% -> 94.0% (-1.12)",
                "Windows unelevated managed line: 96.95% -> 96.85% (-0.10)",
            ],
            tool.decreases(
                report(),
                report(
                    windows=("96.85", "93.30"), linux=("92.01", "89.80"), native="94.0"
                ),
            ),
        )

    def test_the_tolerance_is_exact_just_under_at_and_over_a_tenth(self):
        for current, reported in (
            ("96.86", False),
            ("96.85", True),
            ("96.84", True),
        ):
            with self.subTest(current=current):
                found = tool.decreases(report(), report(windows=(current, "93.24")))
                self.assertEqual(reported, bool(found), found)

    def test_a_drop_of_ninety_hundredths_is_exact_not_float_rounded(self):
        before = report(linux=("92.10", "90.00"))
        self.assertEqual([], tool.decreases(before, report(linux=("92.01", "90.00"))))
        self.assertEqual(
            ["Linux managed line: 92.10% -> 92.00% (-0.10)"],
            tool.decreases(before, report(linux=("92.00", "90.00"))),
        )

    def test_ten_successive_small_drops_are_caught_by_the_recorded_figures(self):
        nightly = report()
        for night in range(1, 11):
            following = report(
                windows=(str(Decimal("96.95") - Decimal("0.09") * night), "93.24")
            )
            self.assertEqual([], tool.decreases(nightly, following), night)
            nightly = following
        self.assertEqual(
            ["Windows managed line: 96.95% recorded -> 96.05% (-0.90)"],
            tool.decreases(nightly, nightly, recorded_file()),
        )

    def test_recorded_figures_are_compared_by_platform_name_and_measure(self):
        recorded = recorded_file()
        self.assertEqual([], tool.decreases(None, report(), recorded))
        self.assertEqual(
            [
                "Linux native function: 96.4% recorded -> 96.0% (-0.4)",
                "Windows native line: 96.6% recorded -> 96.5% (-0.1)",
            ],
            tool.decreases(
                None,
                report(windows_native="96.5", linux_native={"functions": "96.0"}),
                recorded,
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
        self.assertEqual(
            [], tool.decreases(None, report(windows=None), recorded_file())
        )

    def test_command_line_prints_one_decrease_per_line(self):
        with tempfile.TemporaryDirectory() as directory:
            previous = Path(directory, "previous.md")
            current = Path(directory, "current.md")
            recorded = Path(directory, "recorded.json")
            previous.write_text(report(), encoding="utf-8")
            current.write_text(report(linux=("91.00", "89.00")), encoding="utf-8")
            recorded.write_text(recorded_file(), encoding="utf-8")
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                tool.main(
                    [
                        "--previous",
                        str(previous),
                        "--recorded",
                        str(recorded),
                        "--current",
                        str(current),
                    ]
                )
            self.assertEqual(
                "Linux managed branch: 89.96% -> 89.00% (-0.96)\n"
                "Linux managed line: 92.01% -> 91.00% (-1.01)\n"
                "Linux managed branch: 89.96% recorded -> 89.00% (-0.96)\n"
                "Linux managed line: 92.01% recorded -> 91.00% (-1.01)\n",
                output.getvalue(),
            )

    def test_command_line_rejects_a_missing_or_malformed_input(self):
        with tempfile.TemporaryDirectory() as directory:
            current = Path(directory, "current.md")
            current.write_text(report(), encoding="utf-8")
            malformed = Path(directory, "recorded.json")
            malformed.write_text("{", encoding="utf-8")
            for arguments in (
                ["--previous", str(Path(directory, "absent.md"))],
                ["--recorded", str(malformed)],
            ):
                with self.subTest(arguments=arguments):
                    with (
                        contextlib.redirect_stderr(io.StringIO()),
                        self.assertRaises(SystemExit) as exit_context,
                    ):
                        tool.main([*arguments, "--current", str(current)])
                    self.assertEqual(1, exit_context.exception.code)


if __name__ == "__main__":
    unittest.main()
