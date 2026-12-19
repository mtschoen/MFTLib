import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

TOOL = Path(__file__).with_name("query_instrumentation_trx.py").resolve()


class QueryInstrumentationTrxTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.path = Path(directory.name) / "fixture.trx"

    def validate(self):
        return subprocess.run(
            [sys.executable, str(TOOL), str(self.path)],
            capture_output=True,
            text=True,
            check=False,
        )

    def assert_rejected(self, message):
        result = self.validate()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(message, result.stderr)

    def test_missing_file_is_rejected(self):
        self.assert_rejected("TRX not found")

    def test_malformed_documents_are_rejected(self):
        for document in ("<broken", "<Root/>", "<TestRun/>"):
            with self.subTest(document=document):
                self.path.write_text(document, encoding="utf-8")
                self.assert_rejected("Malformed query instrumentation TRX")

    def test_invalid_counters_and_outcomes_are_rejected(self):
        cases = (
            (
                '<TestRun><ResultSummary><Counters total="22" passed="22" failed="0" notExecuted="0"/></ResultSummary></TestRun>',
                "below the required 23",
            ),
            (
                '<TestRun><ResultSummary><Counters total="24" passed="23" failed="1" notExecuted="0"/></ResultSummary></TestRun>',
                "failed test(s)",
            ),
            (
                '<TestRun><ResultSummary><Counters total="24" passed="23" failed="0" notExecuted="1"/></ResultSummary></TestRun>',
                "skipped test(s)",
            ),
            (
                '<TestRun><Results><UnitTestResult outcome="NotExecuted"/></Results><ResultSummary><Counters total="24" passed="23" failed="0" notExecuted="0"/></ResultSummary></TestRun>',
                "skipped test(s)",
            ),
            (
                '<TestRun><ResultSummary><Counters total="24" passed="23" failed="0" notExecuted="0"/></ResultSummary></TestRun>',
                "does not equal passed",
            ),
            (
                '<TestRun><ResultSummary><Counters total="bad" passed="23" failed="0" notExecuted="0"/></ResultSummary></TestRun>',
                "invalid",
            ),
        )
        for document, message in cases:
            with self.subTest(message=message):
                self.path.write_text(document, encoding="utf-8")
                self.assert_rejected(message)

    def test_valid_document_reports_counts(self):
        self.path.write_text(
            '<TestRun><ResultSummary><Counters total="23" passed="23" failed="0" notExecuted="0"/></ResultSummary></TestRun>',
            encoding="utf-8",
        )
        result = self.validate()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('"Passed": 23', result.stdout)
        self.assertIn('"Total": 23', result.stdout)
        self.assertIn(
            "Query instrumentation tests passed: 23/23 passed, 0 failed, 0 skipped.",
            result.stdout,
        )


if __name__ == "__main__":
    unittest.main()
