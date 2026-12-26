import importlib.util
import io
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path

TOOL = Path(__file__).with_name("trx_outcomes.py").resolve()
SPECIFICATION = importlib.util.spec_from_file_location("trx_outcomes", TOOL)
tool = importlib.util.module_from_spec(SPECIFICATION)
SPECIFICATION.loader.exec_module(tool)

NAMESPACE = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"


def result(name, outcome, message=None, row=""):
    output = (
        f"<Output><ErrorInfo><Message>{message}</Message></ErrorInfo></Output>"
        if message
        else ""
    )
    return (
        f'<UnitTestResult testId="{name}" testName="{name}{row}" outcome="{outcome}">'
        f"{output}</UnitTestResult>"
    )


def trx(*results, names=(), outcome="Completed", counters=(1, 1, 0)):
    definitions = "".join(
        f'<UnitTest id="{name}" name="{name}"><TestMethod className="Suite.Tests" name="{name}"/></UnitTest>'
        for name in names
    )
    passed, executed, failed = counters
    return (
        f'<TestRun xmlns="{NAMESPACE}"><Results>{"".join(results)}</Results>'
        f"<TestDefinitions>{definitions}</TestDefinitions>"
        f'<ResultSummary outcome="{outcome}">'
        f'<Counters passed="{passed}" executed="{executed}" failed="{failed}"/>'
        "</ResultSummary></TestRun>"
    )


class TrxOutcomeTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.trx = Path(directory.name) / "tests.trx"
        self.allowlist = Path(directory.name) / "allowed.txt"
        self.allowlist.write_text("# comment\n\n", encoding="utf-8")

    def run_tool(self, *arguments):
        output, errors = io.StringIO(), io.StringIO()
        with redirect_stdout(output), redirect_stderr(errors):
            status = tool.main([*arguments])
        return status, output.getvalue() + errors.getvalue()

    def skipped(self, content):
        self.trx.write_text(content, encoding="utf-8")
        return self.run_tool("skipped", str(self.trx), str(self.allowlist))

    def test_a_run_without_skips_succeeds(self):
        self.assertEqual(0, self.skipped(trx(result("A", "Passed"), names=["A"]))[0])

    def test_every_skip_is_listed_with_its_message(self):
        status, output = self.skipped(
            trx(
                result("A", "Passed"),
                result("B", "NotExecuted", "Needs\n  Windows"),
                result("C", "Inconclusive", row=" (1)"),
                names=["A", "B", "C"],
            )
        )
        self.assertEqual(1, status)
        self.assertIn("Suite.Tests.B: Needs Windows", output)
        self.assertIn("Suite.Tests.C: no skip message", output)
        self.assertNotIn("Suite.Tests.A", output)
        self.assertIn("2 core test(s)", output)

    def test_only_the_allowed_name_may_skip(self):
        self.allowlist.write_text("Suite.Tests.B # one processor\n", encoding="utf-8")
        names = ["A", "B", "BB"]
        allowed = trx(result("A", "Passed"), result("B", "NotExecuted"), names=names)
        self.assertEqual(0, self.skipped(allowed)[0])
        status, output = self.skipped(
            trx(result("B", "NotExecuted"), result("BB", "NotExecuted"), names=names)
        )
        self.assertEqual(1, status)
        self.assertIn("1 core test(s)", output)

    def test_an_allowlist_entry_needs_a_reason(self):
        for line in ("Suite.Tests.B", "Suite.Tests.B # "):
            with self.subTest(line=line):
                self.allowlist.write_text(line + "\n", encoding="utf-8")
                status, output = self.skipped(trx(result("A", "Passed"), names=["A"]))
                self.assertEqual(1, status)
                self.assertIn("gives no reason", output)

    def test_an_empty_missing_or_foreign_report_fails(self):
        for content in (trx(), "not xml", "<coverage/>"):
            with self.subTest(content=content):
                self.assertEqual(1, self.skipped(content)[0])
        self.trx.unlink()
        status, output = self.run_tool("skipped", str(self.trx), str(self.allowlist))
        self.assertEqual(1, status)
        self.assertIn("Cannot read the TRX file", output)

    def test_the_repository_allowlist_is_readable(self):
        self.assertIsInstance(
            tool.read_allowlist(TOOL.with_name("core-skipped-tests.txt")), set
        )

    def test_passed_accepts_only_a_completed_run_without_failures(self):
        cases = (
            ("Completed", (2, 2, 0), 0),
            ("Completed", (0, 0, 0), 1),
            ("Completed", (1, 2, 0), 1),
            ("Failed", (1, 2, 1), 1),
            ("Aborted", (2, 2, 0), 1),
        )
        for outcome, counters, expected in cases:
            with self.subTest(outcome=outcome, counters=counters):
                self.trx.write_text(
                    trx(outcome=outcome, counters=counters), encoding="utf-8"
                )
                self.assertEqual(expected, self.run_tool("passed", str(self.trx))[0])
        self.trx.unlink()
        self.assertEqual(1, self.run_tool("passed", str(self.trx))[0])


if __name__ == "__main__":
    unittest.main()
