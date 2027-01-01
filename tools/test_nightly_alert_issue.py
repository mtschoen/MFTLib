import contextlib
import importlib.util
import io
import json
import unittest
import urllib.error
from pathlib import Path
from typing import ClassVar
from unittest import mock

TOOL = Path(__file__).with_name("nightly_alert_issue.py").resolve()
SPECIFICATION = importlib.util.spec_from_file_location("nightly_alert_issue", TOOL)
tool = importlib.util.module_from_spec(SPECIFICATION)
SPECIFICATION.loader.exec_module(tool)

RUN_URL = "https://forge.example/run/9"
DATE = "2026-12-08"
FIRST_PAGE = "GET /issues?state=open&type=issues&limit=50&page=1"
FAILURE_MARKER = [{"number": 12, "title": "Nightly test run failed"}]
NEAR_MISS = [{"number": 13, "title": "Nightly test run failed again"}]
DECREASE_MARKER = [{"number": 14, "title": "Nightly coverage decreased"}]
DECREASES = "Linux managed line: 92.01% -> 91.00% (-1.01)"
MACOS_MARKER = [{"number": 15, "title": "Nightly macOS test run failed"}]


class FakeForge:
    """Records every call and serves separate issue and label pages."""

    def __init__(
        self,
        first_page=(),
        pages=None,
        failure=None,
        *,
        label_pages=None,
        label_failure=None,
    ):
        self.pages = dict(pages or {1: list(first_page)})
        self.failure = failure
        self.label_pages = label_pages or {}
        self.label_failure = label_failure
        self.calls = []

    def __call__(self, method, path, body=None):
        self.calls.append((method, path, body))
        if self.failure is not None:
            raise self.failure
        if method == "GET":
            page = int(path.rsplit("page=", 1)[1])
            if path.startswith("/issues?"):
                return self.pages.get(page, [])
            if path.startswith("/labels?"):
                if self.label_failure is not None:
                    raise self.label_failure
                return self.label_pages.get(page, [])
            raise AssertionError(f"Unexpected GET {path}")
        if (method, path) == ("POST", "/issues"):
            return {"number": 77}
        return {}

    def writes(self):
        return [call for call in self.calls if call[0] != "GET"]


def results(forge, words, run_url=RUN_URL, date=DATE):
    return tool.report_results(forge, words, run_url, date)


def decrease(forge, text, run_url=RUN_URL, date=DATE):
    return tool.report_decrease(forge, text, run_url, date)


class ResultsTests(unittest.TestCase):
    def test_a_failure_with_no_open_issue_files_one(self):
        forge = FakeForge()
        outcome = results(
            forge,
            "windows-coverage=success linux-coverage=failure docs=success publish-report=skipped",
        )
        self.assertEqual("created 77", outcome)
        self.assertEqual(
            [FIRST_PAGE, "POST /issues"], [" ".join(call[:2]) for call in forge.calls]
        )
        body = forge.calls[1][2]
        self.assertNotIn("labels", body)
        self.assertEqual("Nightly test run failed", body["title"])
        self.assertIn(
            "- 2026-12-08: failed jobs: linux-coverage\n- Run: https://forge.example/run/9",
            body["body"],
        )
        self.assertTrue(body["body"].startswith("## Mechanism"))

    def test_floor_failures_name_each_figure_value_and_threshold_in_the_evidence(self):
        floor = (
            "Linux native branch: 79.50% is below its threshold 80%;"
            "Windows native line: unavailable (native-coverage.cobertura.xml missing), threshold 80%"
        )
        forge = FakeForge()
        outcome = tool.report_results(
            forge, "coverage-floor=failure linux-coverage=success", RUN_URL, DATE, floor
        )
        self.assertEqual("created 77", outcome)
        self.assertIn(
            "- 2026-12-08: failed jobs: coverage-floor\n"
            "- Coverage below threshold:\n"
            "  - Linux native branch: 79.50% is below its threshold 80%\n"
            "  - Windows native line: unavailable (native-coverage.cobertura.xml missing), threshold 80%\n"
            "- Run: https://forge.example/run/9",
            forge.calls[1][2]["body"],
        )
        commented = FakeForge(FAILURE_MARKER)
        tool.report_results(commented, "coverage-floor=failure", RUN_URL, DATE, floor)
        self.assertIn(
            "  - Linux native branch: 79.50% is below its threshold 80%",
            commented.calls[1][2]["body"],
        )

    def test_floor_failures_without_a_failed_job_do_not_open_an_issue(self):
        forge = FakeForge()
        self.assertEqual(
            "none",
            tool.report_results(forge, "coverage-floor=success", RUN_URL, DATE, "x: y"),
        )

    def test_a_failure_with_the_issue_open_comments_on_it(self):
        forge = FakeForge(FAILURE_MARKER)
        outcome = results(forge, "windows-coverage=cancelled linux-coverage=failure")
        self.assertEqual("commented 12", outcome)
        self.assertEqual(2, len(forge.calls))
        method, path, body = forge.calls[1]
        self.assertEqual(("POST", "/issues/12/comments"), (method, path))
        self.assertIn("failed jobs: windows-coverage linux-coverage", body["body"])
        self.assertTrue(body["body"].startswith("Failed again.\n\n"))

    def test_a_windows_debug_failure_files_the_issue_and_a_skip_does_not(self):
        forge = FakeForge()
        outcome = results(forge, "windows-coverage=success windows-debug=failure linux-coverage=success")
        self.assertEqual("created 77", outcome)
        self.assertIn("failed jobs: windows-debug", forge.calls[1][2]["body"])
        self.assertEqual("none", results(FakeForge(), "windows-coverage=success windows-debug=skipped"))

    def test_a_near_miss_title_is_not_the_marker(self):
        forge = FakeForge(NEAR_MISS)
        self.assertEqual("created 77", results(forge, "linux-coverage=failure"))

    def test_the_failure_marker_is_not_the_decrease_marker(self):
        forge = FakeForge(FAILURE_MARKER)
        self.assertEqual("created 77", decrease(forge, DECREASES))

    def test_a_green_nightly_closes_the_open_issue(self):
        forge = FakeForge(FAILURE_MARKER)
        outcome = results(
            forge,
            "windows-coverage=success linux-coverage=success publish-report=skipped",
        )
        self.assertEqual("closed 12", outcome)
        self.assertEqual(
            [
                (
                    "POST",
                    "/issues/12/comments",
                    {
                        "body": "The nightly run passed.\n\n- 2026-12-08\n- Run: https://forge.example/run/9"
                    },
                ),
                ("PATCH", "/issues/12", {"state": "closed"}),
            ],
            forge.writes(),
        )

    def test_a_green_nightly_with_no_open_issue_does_nothing(self):
        forge = FakeForge()
        self.assertEqual("none", results(forge, "windows-coverage=success"))
        self.assertEqual(1, len(forge.calls))
        self.assertEqual([], forge.writes())

    def test_an_unknown_result_fails_before_any_forge_call(self):
        forge = FakeForge()
        with self.assertRaises(tool.ForgeError) as raised:
            results(forge, "windows-coverage=bogus")
        self.assertEqual(
            "Unexpected job result: windows-coverage=bogus", str(raised.exception)
        )
        self.assertEqual([], forge.calls)

    def test_a_failed_lookup_writes_nothing(self):
        forge = FakeForge(failure=tool.ForgeError("GET: HTTP 500"))
        with self.assertRaises(tool.ForgeError):
            results(forge, "linux-coverage=failure")
        self.assertEqual([], forge.writes())


class DecreaseTests(unittest.TestCase):
    def test_a_decrease_with_no_open_issue_files_one(self):
        forge = FakeForge()
        self.assertEqual("created 77", decrease(forge, DECREASES))
        self.assertEqual(
            [FIRST_PAGE, "POST /issues"], [" ".join(call[:2]) for call in forge.calls]
        )
        body = forge.calls[1][2]
        self.assertNotIn("labels", body)
        self.assertEqual("Nightly coverage decreased", body["title"])
        self.assertIn(
            "  - Linux managed line: 92.01% -> 91.00% (-1.01)\n- Run: https://forge.example/run/9",
            body["body"],
        )

    def test_several_decreases_become_one_bullet_each(self):
        forge = FakeForge()
        decrease(
            forge, "Linux managed line: 1% -> 0% (-1)\nLinux native line: 2% -> 1% (-1)"
        )
        evidence = forge.calls[1][2]["body"]
        self.assertIn(
            "- 2026-12-08, against the previous nightly or recorded figures:\n"
            "  - Linux managed line: 1% -> 0% (-1)\n"
            "  - Linux native line: 2% -> 1% (-1)\n"
            "- Run: https://forge.example/run/9",
            evidence,
        )

    def test_a_decrease_with_the_issue_open_comments_on_it(self):
        forge = FakeForge(DECREASE_MARKER)
        self.assertEqual("commented 14", decrease(forge, DECREASES))
        self.assertEqual(2, len(forge.calls))
        self.assertTrue(
            forge.calls[1][2]["body"].startswith("Coverage decreased again.\n\n")
        )

    def test_no_decrease_writes_nothing_and_never_closes_the_issue(self):
        forge = FakeForge(DECREASE_MARKER)
        self.assertEqual("none", decrease(forge, ""))
        self.assertEqual("none", decrease(forge, " \n\t"))
        self.assertEqual([], forge.calls)

    def test_a_failed_lookup_writes_no_decrease_issue(self):
        forge = FakeForge(failure=tool.ForgeError("GET: HTTP 500"))
        with self.assertRaises(tool.ForgeError):
            decrease(forge, DECREASES)
        self.assertEqual([], forge.writes())


class MacosTests(unittest.TestCase):
    def macos(self, forge, words):
        environment = {
            "RUN_URL": RUN_URL,
            "DATE": DATE,
            "RESULTS": words,
            "FLOOR_FAILURES": "Linux managed line: 1% is below its threshold 80%",
        }
        return tool.run("macos", environment, forge)

    def test_a_failure_with_no_open_issue_files_the_macos_issue(self):
        full_page = [{"id": 1, "name": "Queue:wait"}] + [
            {"id": index, "name": f"other:{index}"} for index in range(2, 51)
        ]
        forge = FakeForge(
            label_pages={1: full_page, 2: [{"id": 57, "name": "queue:wait"}]}
        )
        self.assertEqual("created 77", self.macos(forge, "test-macos=failure"))
        self.assertEqual(1, len(forge.writes()))
        _, _, body = forge.writes()[0]
        self.assertEqual("[57]", json.dumps(body.get("labels")))
        self.assertEqual(
            [
                FIRST_PAGE,
                "GET /labels?limit=50&page=1",
                "GET /labels?limit=50&page=2",
                "POST /issues",
            ],
            [" ".join(call[:2]) for call in forge.calls],
        )
        self.assertEqual("Nightly macOS test run failed", body["title"])
        self.assertIn(
            "- 2026-12-08: failed jobs: test-macos\n- Run: https://forge.example/run/9",
            body["body"],
        )
        for text in (
            "## Mechanism",
            "## Evidence",
            "## Detection",
            "## Done when",
            "macos-alert job of the macos-tests workflow",
        ):
            self.assertIn(text, body["body"])
        self.assertNotIn("Coverage below threshold", body["body"])

    def test_an_unusable_hold_label_fails_without_writing(self):
        for label in (
            {"id": 57, "name": "Queue:wait"},
            {"name": "queue:wait"},
            {"id": 0, "name": "queue:wait"},
            {"id": True, "name": "queue:wait"},
            {"id": "57", "name": "queue:wait"},
        ):
            with self.subTest(label=label):
                forge = FakeForge(label_pages={1: [label]})
                with self.assertRaisesRegex(tool.ForgeError, "queue:wait"):
                    self.macos(forge, "test-macos=failure")
                self.assertEqual([], forge.writes())

    def test_a_label_read_error_fails_without_writing(self):
        forge = FakeForge(label_failure=tool.ForgeError("GET /labels: HTTP 403"))
        with self.assertRaisesRegex(tool.ForgeError, "GET /labels: HTTP 403"):
            self.macos(forge, "test-macos=failure")
        self.assertEqual([], forge.writes())

    def test_a_failure_with_the_issue_open_comments_on_it(self):
        forge = FakeForge(FAILURE_MARKER + MACOS_MARKER)
        self.assertEqual("commented 15", self.macos(forge, "test-macos=cancelled"))
        self.assertEqual(
            [FIRST_PAGE, "POST /issues/15/comments"],
            [" ".join(call[:2]) for call in forge.calls],
        )
        body = forge.calls[1][2]
        self.assertTrue(body["body"].startswith("Failed again.\n\n"))

    def test_a_pass_closes_the_open_issue(self):
        forge = FakeForge(FAILURE_MARKER + MACOS_MARKER)
        self.assertEqual("closed 15", self.macos(forge, "test-macos=success"))
        self.assertEqual(
            [
                ("GET", FIRST_PAGE.removeprefix("GET "), None),
                (
                    "POST",
                    "/issues/15/comments",
                    {
                        "body": "The nightly macOS run passed.\n\n- 2026-12-08\n- Run: https://forge.example/run/9"
                    },
                ),
                ("PATCH", "/issues/15", {"state": "closed"}),
            ],
            forge.calls,
        )

    def test_a_pass_with_no_open_issue_does_nothing(self):
        forge = FakeForge()
        self.assertEqual("none", self.macos(forge, "test-macos=success"))
        self.assertEqual([], forge.writes())

    def test_neither_workflow_touches_the_other_issue(self):
        forge = FakeForge(FAILURE_MARKER)
        self.assertEqual("none", self.macos(forge, "test-macos=success"))
        self.assertEqual([], forge.writes())
        forge = FakeForge(MACOS_MARKER)
        self.assertEqual("none", results(forge, "linux-coverage=success"))
        self.assertEqual([], forge.writes())


class FindOpenIssueTests(unittest.TestCase):
    def full_page(self, offset=0):
        return [
            {"number": offset + index, "title": f"Other {offset + index}"}
            for index in range(50)
        ]

    def test_finds_the_issue_on_a_later_page(self):
        forge = FakeForge(
            pages={
                1: self.full_page(),
                2: [{"number": 99, "title": "Nightly test run failed"}],
            }
        )
        self.assertEqual(99, tool.find_open_issue(forge, "Nightly test run failed"))
        self.assertEqual(2, len(forge.calls))

    def test_a_short_page_ends_the_search(self):
        forge = FakeForge(
            pages={1: [{"number": 1, "title": "Other"}], 2: FAILURE_MARKER}
        )
        self.assertIsNone(tool.find_open_issue(forge, "Nightly test run failed"))
        self.assertEqual(1, len(forge.calls))

    def test_the_search_stops_after_the_page_cap(self):
        forge = FakeForge(pages={page: self.full_page() for page in range(1, 60)})
        self.assertIsNone(tool.find_open_issue(forge, "Nightly test run failed"))
        self.assertEqual(40, len(forge.calls))


class ForgeClientTests(unittest.TestCase):
    class Response(io.BytesIO):
        def __enter__(self):
            return self

        def __exit__(self, *details):
            self.close()

    def client(self, answer):
        requests = []

        def urlopen(request):
            requests.append(request)
            if isinstance(answer, Exception):
                raise answer
            return self.Response(answer)

        return tool.ForgeClient(
            "https://forge.example", "owner/repo", "secret", urlopen
        ), requests

    def test_a_read_sends_the_token_and_no_body(self):
        client, requests = self.client(b'[{"number": 3}]')
        self.assertEqual([{"number": 3}], client("GET", "/issues?page=1"))
        request = requests[0]
        self.assertEqual(
            "https://forge.example/api/v1/repos/owner/repo/issues?page=1",
            request.full_url,
        )
        self.assertEqual("GET", request.get_method())
        self.assertEqual("token secret", request.get_header("Authorization"))
        self.assertIsNone(request.data)

    def test_a_write_sends_a_json_body(self):
        client, requests = self.client(b'{"number": 5}')
        self.assertEqual({"number": 5}, client("POST", "/issues", {"title": "t"}))
        request = requests[0]
        self.assertEqual("POST", request.get_method())
        self.assertEqual("application/json", request.get_header("Content-type"))
        self.assertEqual({"title": "t"}, json.loads(request.data))

    def test_an_empty_response_decodes_to_none(self):
        client, _ = self.client(b"")
        self.assertIsNone(client("PATCH", "/issues/1", {"state": "closed"}))

    def test_an_http_error_becomes_a_forge_error(self):
        error = urllib.error.HTTPError(
            "https://forge.example", 403, "Forbidden", {}, None
        )
        client, _ = self.client(error)
        with self.assertRaisesRegex(tool.ForgeError, "GET /issues: HTTP 403"):
            client("GET", "/issues")

    def test_a_connection_failure_becomes_a_forge_error(self):
        client, _ = self.client(urllib.error.URLError("refused"))
        with self.assertRaisesRegex(tool.ForgeError, "GET /issues"):
            client("GET", "/issues")


class CommandLineTests(unittest.TestCase):
    ENVIRONMENT: ClassVar[dict[str, str]] = {
        "SERVER_URL": "https://forge.example",
        "REPOSITORY": "owner/repo",
        "GITEA_TOKEN": "secret",
        "RUN_URL": RUN_URL,
        "DATE": DATE,
        "RESULTS": "linux-coverage=failure",
        "DECREASES": DECREASES,
    }

    def test_results_is_the_default_mode(self):
        forge = FakeForge()
        environment = {
            key: value for key, value in self.ENVIRONMENT.items() if key != "DECREASES"
        }
        with (
            mock.patch.dict(tool.os.environ, environment, clear=True),
            mock.patch.object(tool, "ForgeClient", return_value=forge) as client,
            contextlib.redirect_stdout(io.StringIO()) as output,
        ):
            tool.main([])
        client.assert_called_once_with("https://forge.example", "owner/repo", "secret")
        self.assertEqual("created 77\n", output.getvalue())
        self.assertEqual("Nightly test run failed", forge.calls[1][2]["title"])

    def test_floor_failures_are_read_from_the_environment(self):
        forge = FakeForge()
        environment = {
            **self.ENVIRONMENT,
            "RESULTS": "coverage-floor=failure",
            "FLOOR_FAILURES": "Linux managed line: 79.00% is below its threshold 80%",
        }
        self.assertEqual("created 77", tool.run("results", environment, forge))
        self.assertIn(
            "  - Linux managed line: 79.00% is below its threshold 80%",
            forge.calls[1][2]["body"],
        )

    def test_decrease_mode_reads_decreases(self):
        forge = FakeForge()
        self.assertEqual("created 77", tool.run("decrease", self.ENVIRONMENT, forge))
        self.assertEqual("Nightly coverage decreased", forge.calls[1][2]["title"])

    def test_the_command_line_accepts_macos_mode(self):
        with (
            mock.patch.object(tool, "run", return_value="none") as run,
            contextlib.redirect_stdout(io.StringIO()),
        ):
            tool.main(["macos"])
        run.assert_called_once_with("macos", tool.os.environ)

    def test_the_date_defaults_to_today_in_utc(self):
        forge = FakeForge()
        environment = {
            key: value for key, value in self.ENVIRONMENT.items() if key != "DATE"
        }
        tool.run("results", environment, forge)
        self.assertRegex(
            forge.calls[1][2]["body"],
            r"- \d{4}-\d{2}-\d{2}: failed jobs: linux-coverage",
        )

    def test_a_missing_variable_is_named(self):
        environment = {
            key: value for key, value in self.ENVIRONMENT.items() if key != "RESULTS"
        }
        with self.assertRaisesRegex(tool.ForgeError, "RESULTS is not set"):
            tool.run("results", environment, FakeForge())

    def test_a_missing_forge_variable_is_named_before_any_call(self):
        environment = {
            key: value
            for key, value in self.ENVIRONMENT.items()
            if key != "GITEA_TOKEN"
        }
        with self.assertRaisesRegex(tool.ForgeError, "GITEA_TOKEN is not set"):
            tool.run("results", environment)

    def test_an_unknown_mode_exits_with_usage_status(self):
        with (
            contextlib.redirect_stderr(io.StringIO()),
            self.assertRaises(SystemExit) as raised,
        ):
            tool.main(["bogus"])
        self.assertEqual(2, raised.exception.code)

    def test_a_forge_failure_exits_one(self):
        failure = tool.ForgeError("GET /issues: HTTP 500")
        with (
            mock.patch.object(tool, "run", side_effect=failure),
            contextlib.redirect_stderr(io.StringIO()) as errors,
            self.assertRaises(SystemExit) as raised,
        ):
            tool.main(["results"])
        self.assertEqual(1, raised.exception.code)
        self.assertIn("GET /issues: HTTP 500", errors.getvalue())

    def test_the_outcome_is_printed_on_standard_output(self):
        with (
            mock.patch.object(tool, "run", return_value="created 77") as run,
            contextlib.redirect_stdout(io.StringIO()) as output,
        ):
            tool.main(["decrease"])
        run.assert_called_once_with("decrease", tool.os.environ)
        self.assertEqual("created 77\n", output.getvalue())

    def test_the_tool_text_has_no_em_dash(self):
        self.assertNotIn("\u2014", TOOL.read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
