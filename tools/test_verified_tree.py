import importlib.util
import io
import unittest
import urllib.error
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest import mock

TOOL = Path(__file__).with_name("verified_tree.py").resolve()
SPECIFICATION = importlib.util.spec_from_file_location("verified_tree", TOOL)
tool = importlib.util.module_from_spec(SPECIFICATION)
SPECIFICATION.loader.exec_module(tool)

TREE = "t" * 40


def run(
    identifier,
    commit,
    event="push",
    branch="pr-crew/merge-train/batch",
    conclusion="success",
    path="test.yml@refs/heads/x",
):
    return {
        "id": identifier,
        "head_sha": commit,
        "event": event,
        "head_branch": branch,
        "conclusion": conclusion,
        "status": "completed",
        "path": path,
    }


def jobs(**conclusions):
    names = {
        "windows": "success",
        "linux": "success",
        "docs": "success",
        "linux-package": "success",
    }
    names.update({key.replace("_", "-"): value for key, value in conclusions.items()})
    return [
        {"name": name, "conclusion": conclusion} for name, conclusion in names.items()
    ]


class FakeClient:
    def __init__(self, runs, trees, job_lists=None, error=None):
        self.runs, self.trees, self.job_lists, self.error = (
            runs,
            trees,
            job_lists or {},
            error,
        )

    def get(self, path, query=None):
        if self.error:
            raise self.error
        if path == "actions/runs":
            return {"workflow_runs": self.runs if query["page"] == 1 else []}
        if path.startswith("git/commits/"):
            return {"commit": {"tree": {"sha": self.trees[path.rsplit("/", 1)[1]]}}}
        identifier = int(path.split("/")[2])
        return {"jobs": self.job_lists.get(identifier, jobs())}


class VerifiedTreeTests(unittest.TestCase):
    def test_reuses_the_merge_train_run_with_the_same_tree(self):
        client = FakeClient([run(5, "a"), run(4, "b")], {"a": "other", "b": TREE})
        verified, reason = tool.lookup(client, TREE)
        self.assertEqual(4, verified["id"])
        self.assertIsNone(reason)

    def test_a_pull_request_run_is_not_evidence(self):
        client = FakeClient(
            [run(5, "a", event="pull_request", branch="feature")], {"a": TREE}
        )
        verified, reason = tool.lookup(client, TREE)
        self.assertIsNone(verified)
        self.assertIn("none of the 0", reason)

    def test_a_run_of_another_workflow_or_branch_is_not_evidence(self):
        client = FakeClient(
            [run(5, "a", path="aislop.yml@refs/heads/x"), run(4, "b", branch="main")],
            {"a": TREE, "b": TREE},
        )
        self.assertIsNone(tool.lookup(client, TREE)[0])

    def test_a_different_tree_is_not_reused(self):
        client = FakeClient([run(5, "a")], {"a": "other"})
        self.assertIsNone(tool.lookup(client, TREE)[0])

    def test_only_the_newest_run_of_a_commit_counts(self):
        client = FakeClient(
            [run(5, "a", conclusion="failure"), run(4, "a")], {"a": TREE}
        )
        verified, reason = tool.lookup(client, TREE)
        self.assertIsNone(verified)
        self.assertIn("concluded failure", reason)

    def test_every_required_job_must_have_succeeded(self):
        for name in ("windows", "linux", "docs", "linux_package"):
            for conclusion in ("skipped", "failure", "cancelled"):
                client = FakeClient(
                    [run(5, "a")], {"a": TREE}, {5: jobs(**{name: conclusion})}
                )
                verified, reason = tool.lookup(client, TREE)
                self.assertIsNone(verified, f"{name} {conclusion}")
                self.assertIn(conclusion, reason)

    def test_a_missing_job_is_refused(self):
        client = FakeClient([run(5, "a")], {"a": TREE}, {5: jobs()[:-1]})
        self.assertIsNone(tool.lookup(client, TREE)[0])

    def test_an_api_error_fails_open(self):
        client = FakeClient([], {}, error=urllib.error.URLError("down"))
        verified, reason = tool.lookup(client, TREE)
        self.assertIsNone(verified)
        self.assertIn("lookup failed", reason)

    def test_main_prints_the_run_only_for_a_main_push_with_a_token(self):
        environment = {
            "GITHUB_EVENT_NAME": "push",
            "GITHUB_REF": "refs/heads/main",
            "GITHUB_SERVER_URL": "https://forge.invalid",
            "GITHUB_REPOSITORY": "team/repo",
            "VERIFIED_TREE_TOKEN": "token",
        }
        client = FakeClient([run(9, "a")], {"a": TREE})
        with (
            mock.patch.object(tool, "ForgeClient", return_value=client),
            mock.patch.object(tool, "head_tree", return_value=TREE),
        ):
            output, diagnostic = io.StringIO(), io.StringIO()
            with redirect_stdout(output), redirect_stderr(diagnostic):
                self.assertEqual(0, tool.main(environment))
            self.assertEqual("9\n", output.getvalue())
            self.assertIn("Reusing run 9", diagnostic.getvalue())
            for change in (
                {"GITHUB_REF": "refs/heads/pr-crew/merge-train/x"},
                {"GITHUB_EVENT_NAME": "pull_request"},
                {"VERIFIED_TREE_TOKEN": ""},
            ):
                output = io.StringIO()
                with redirect_stdout(output), redirect_stderr(io.StringIO()):
                    self.assertEqual(0, tool.main({**environment, **change}))
                self.assertEqual("", output.getvalue())

    def test_main_fails_open_when_git_cannot_name_the_tree(self):
        environment = {
            "GITHUB_EVENT_NAME": "push",
            "GITHUB_REF": "refs/heads/main",
            "GITHUB_SERVER_URL": "https://forge.invalid",
            "GITHUB_REPOSITORY": "team/repo",
            "VERIFIED_TREE_TOKEN": "token",
        }
        with (
            mock.patch.object(tool, "ForgeClient"),
            mock.patch.object(tool, "head_tree", side_effect=ValueError("no git")),
        ):
            output = io.StringIO()
            with redirect_stdout(output), redirect_stderr(io.StringIO()):
                self.assertEqual(0, tool.main(environment))
            self.assertEqual("", output.getvalue())


if __name__ == "__main__":
    unittest.main()
