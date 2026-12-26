import contextlib
import importlib.util
import io
import json
import re
import tempfile
import unittest
import urllib.error
from pathlib import Path

TOOL = Path(__file__).with_name("post_advisory_coverage.py").resolve()
SPECIFICATION = importlib.util.spec_from_file_location("post_advisory_coverage", TOOL)
tool = importlib.util.module_from_spec(SPECIFICATION)
SPECIFICATION.loader.exec_module(tool)

NIGHTLY_PATTERN = re.compile(r"^(\d+(?:\.\d+)?)% line coverage$")


class AdvisoryCoverageTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.report = Path(directory.name) / "coverage.cobertura.xml"
        self.summary = Path(directory.name) / "summary.md"
        self.requests = []
        self.environment = {
            "GITHUB_SERVER_URL": "https://forge.invalid",
            "GITHUB_REPOSITORY": "team/repo",
            "GITHUB_SHA": "a" * 40,
            "GITHUB_RUN_ID": "7",
            "GITHUB_TOKEN": "token",
            "GITHUB_STEP_SUMMARY": str(self.summary),
            "TESTS_OUTCOME": "success",
        }

    def post(self, content=None, system="Linux", error=None, **environment):
        if content is not None:
            self.report.write_text(content, encoding="utf-8")

        def urlopen(request, timeout):
            self.assertEqual(30, timeout)
            self.requests.append(request)
            if error:
                raise error
            return contextlib.nullcontext()

        with contextlib.redirect_stdout(io.StringIO()):
            return tool.main(
                [str(self.report), "--system", system],
                {**self.environment, **environment},
                urlopen,
            )

    def posted(self):
        self.assertEqual(1, len(self.requests))
        return json.loads(self.requests[0].data)

    def test_posts_the_percentage_and_the_measuring_system_once(self):
        self.assertEqual(
            0, self.post('<coverage line-rate="0.95125" branch-rate="0.9"/>')
        )
        self.assertEqual(
            {
                "context": "pr-crew/coverage",
                "state": "success",
                "description": "95.13% line coverage (pull request selection, Linux)",
                "target_url": "https://forge.invalid/team/repo/actions/runs/7",
            },
            self.posted(),
        )
        request = self.requests[0]
        self.assertEqual(
            f"https://forge.invalid/api/v1/repos/team/repo/statuses/{'a' * 40}",
            request.full_url,
        )
        self.assertEqual("POST", request.get_method())
        self.assertEqual("token token", request.get_header("Authorization"))
        self.assertIn(
            "Line 95.13%, branch 90.00%, measured on Linux.",
            self.summary.read_text(encoding="utf-8"),
        )

    def test_a_low_percentage_is_still_success_and_never_a_nightly_baseline(self):
        for system in ("Windows", "Linux", "macOS"):
            with self.subTest(system=system):
                self.requests.clear()
                self.post('<coverage line-rate="0.4" branch-rate="0"/>', system)
                self.assertEqual("success", self.posted()["state"])
                self.assertIn(system, self.posted()["description"])
                self.assertIsNone(NIGHTLY_PATTERN.match(self.posted()["description"]))

    def test_failed_tests_and_unreadable_reports_post_unavailable(self):
        valid = '<coverage line-rate="0.9" branch-rate="0.9"/>'
        cases = (
            (valid, "failure", "tests failure"),
            (valid, "", "tests did not run"),
            ('<coverage line-rate="1.5" branch-rate="0.9"/>', "success", "line-rate"),
            ('<coverage line-rate="0.9"/>', "success", "branch-rate"),
            ("<other/>", "success", "no Cobertura report"),
            ("not xml", "success", "unreadable"),
        )
        for content, outcome, cause in cases:
            with self.subTest(content=content, outcome=outcome):
                self.requests.clear()
                self.assertEqual(0, self.post(content, TESTS_OUTCOME=outcome))
                description = self.posted()["description"]
                self.assertTrue(description.startswith("coverage unavailable: "))
                self.assertIn(cause, description)
                self.assertNotIn("%", description)

    def test_a_missing_report_posts_unavailable(self):
        self.assertEqual(0, self.post())
        self.assertIn("coverage unavailable: ", self.posted()["description"])

    def test_a_failed_post_exits_1(self):
        error = urllib.error.URLError("down")
        self.assertEqual(
            1, self.post('<coverage line-rate="1" branch-rate="1"/>', error=error)
        )


if __name__ == "__main__":
    unittest.main()
