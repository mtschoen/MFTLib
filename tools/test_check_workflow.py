import copy
import importlib.util
import unittest
from pathlib import Path

import workflow_core
import yaml

ROOT = Path(__file__).resolve().parent.parent
TOOL = Path(__file__).with_name("check_workflow.py").resolve()
SPECIFICATION = importlib.util.spec_from_file_location("check_workflow", TOOL)
tool = importlib.util.module_from_spec(SPECIFICATION)
SPECIFICATION.loader.exec_module(tool)


class WorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.workflow_text = (ROOT / ".gitea/workflows/test.yml").read_text(
            encoding="utf-8"
        )
        cls.workflow = yaml.safe_load(cls.workflow_text)
        cls.macos_workflow = yaml.safe_load(
            (ROOT / ".gitea/workflows/macos-tests.yml").read_text(encoding="utf-8")
        )
        cls.cache_action = yaml.safe_load(
            (ROOT / ".gitea/actions/native-build-cache/action.yml").read_text(
                encoding="utf-8"
            )
        )
        cls.scanner_config = yaml.safe_load(
            (ROOT / ".aislop/config.yml").read_text(encoding="utf-8")
        )
        cls.adapter_source = (ROOT / "scripts/ci-changed-files.sh").read_text(
            encoding="utf-8"
        )
        cls.classifier_source = (ROOT / "scripts/changed-files.sh").read_text(
            encoding="utf-8"
        )

    def check(
        self,
        workflow=None,
        cache_action=None,
        classifier_source=None,
        macos_workflow=None,
    ):
        return tool.check(
            self.workflow if workflow is None else workflow,
            self.cache_action if cache_action is None else cache_action,
            self.scanner_config,
            self.adapter_source,
            self.classifier_source if classifier_source is None else classifier_source,
            self.macos_workflow if macos_workflow is None else macos_workflow,
        )

    def mutated_workflow(self):
        return copy.deepcopy(self.workflow)

    def test_repository_workflow_satisfies_every_invariant(self):
        self.assertEqual([], self.check())

    def test_layout_and_inner_variable_names_are_not_invariants(self):
        reindented = yaml.safe_load(
            "\n".join("  " + line for line in self.workflow_text.splitlines())
        )
        renamed = copy.deepcopy(reindented)
        inspect_step = tool.step(
            renamed["jobs"]["windows-debug"],
            "Inspect the Debug build (JetBrains InspectCode)",
        )
        inspect_step["run"] = (
            inspect_step["run"]
            .replace("$document", "$xml")
            .replace("$projects", "$project_list")
        )
        coverage_step = tool.step(renamed["jobs"]["windows-coverage"], "Run coverage")
        coverage_step["run"] = coverage_step["run"].replace(
            "$coverageArguments", "$argsList"
        )
        self.assertEqual([], self.check(renamed))

    def assert_rejected(self, workflow, expected):
        failures = self.check(workflow)
        self.assertTrue(any(expected in failure for failure in failures), failures)

    def test_the_core_installs_the_workflow_parser_prerequisite(self):
        mutated = self.mutated_workflow()
        tool.step(mutated["jobs"]["core"], "Install the workflow parser prerequisite")[
            "run"
        ] = "true"
        self.assert_rejected(mutated, "PyYAML")

    def test_debug_inspection_must_include_every_scanner_project(self):
        mutated = self.mutated_workflow()
        inspect_step = tool.step(
            mutated["jobs"]["windows-debug"],
            "Inspect the Debug build (JetBrains InspectCode)",
        )
        inspect_step["run"] = inspect_step["run"].replace("MFTLib.Tests;", "")
        self.assertTrue(any("project" in failure for failure in self.check(mutated)))

    def test_job_conditions_are_invariants(self):
        for name in ("core", "windows", "linux", "linux-package", "docs"):
            with self.subTest(name=name):
                mutated = self.mutated_workflow()
                mutated["jobs"][name]["if"] = "true"
                self.assertTrue(any(name in failure for failure in self.check(mutated)))

    def test_step_guard_regressions_are_invariants(self):
        mutations = (
            ("windows", "Setup MSBuild", "if", "true", "skip_build"),
            (
                "core",
                "Upload test timings",
                "if",
                "steps.changed-files.outputs.skip_build != 'true'",
                "always()",
            ),
            (
                "windows",
                "Test Windows build script",
                "if",
                "steps.changed-files.outputs.run_build_scripts != 'false'",
                "run_build_script",
            ),
            (
                "windows",
                "Test Windows build script",
                "if",
                "false && steps.changed-files.outputs.run_build_script != 'false'",
                "run_build_script",
            ),
        )
        for job, name, key, value, expected in mutations:
            with self.subTest(name=name, expected=expected):
                mutated = self.mutated_workflow()
                tool.step(mutated["jobs"][job], name)[key] = value
                self.assertTrue(
                    any(expected in failure for failure in self.check(mutated))
                )

    def test_syntax_steps_precede_changed_file_detection(self):
        mutated = self.mutated_workflow()
        windows_steps = mutated["jobs"]["windows"]["steps"]
        detector = tool.detector_index(mutated["jobs"]["windows"])
        syntax_steps = [
            step
            for step in windows_steps[:detector]
            if step.get("name")
            in ("Parse every maintained script", "Test script syntax gate")
        ]
        mutated["jobs"]["windows"]["steps"] = [
            step for step in windows_steps if step not in syntax_steps
        ]
        mutated["jobs"]["windows"]["steps"][detector + 1 : detector + 1] = syntax_steps
        self.assertTrue(any("expected" in failure for failure in self.check(mutated)))

    def test_guarded_steps_cannot_be_deleted(self):
        mutated = self.mutated_workflow()
        windows_steps = mutated["jobs"]["windows"]["steps"]
        mutated["jobs"]["windows"]["steps"] = [
            step
            for step in windows_steps
            if step.get("name") != "Smoke Windows NuGet native resolution"
        ]
        self.assertTrue(any("expected" in failure for failure in self.check(mutated)))

    def test_step_guards_must_be_emitted_by_the_detector(self):
        classifier_source = self.classifier_source.replace("build-script ", "", 1)
        self.assertTrue(
            any(
                "run_build_script" in failure
                for failure in self.check(classifier_source=classifier_source)
            )
        )

    def test_native_cache_contract_is_an_invariant(self):
        mutated = copy.deepcopy(self.cache_action)
        tool.step(mutated["runs"], "Cache the native build output")["with"][
            "restore-keys"
        ] = "prefix-"
        self.assertTrue(
            any(
                "restore-keys" in failure
                for failure in self.check(cache_action=mutated)
            )
        )

    def test_native_coverage_selection_is_an_invariant(self):
        mutated = self.mutated_workflow()
        coverage_step = tool.step(
            mutated["jobs"]["windows-coverage"], "Measure native coverage"
        )
        coverage_step["run"] = coverage_step["run"].replace(
            "TestCategory!=RequiresAdmin", "TestCategory=Smoke"
        )
        self.assertTrue(
            any("native coverage" in failure for failure in self.check(mutated))
        )

    def test_trigger_path_filters_are_an_invariant(self):
        mutated = self.mutated_workflow()
        mutated[True]["pull_request"] = {"paths": ["docs/**"]}
        self.assertTrue(
            any("path filters" in failure for failure in self.check(mutated))
        )

    def test_windows_test_command_is_an_invariant(self):
        mutations = {
            "cache condition": ("env", "outcome == 'success' && ", ""),
            "selection": ("run", "'OsSpecific'", "'All'"),
            "cache argument": ("run", "$testArguments += '-NativeOutputSupplied'", ""),
        }
        for name, (key, old, new) in mutations.items():
            with self.subTest(name=name):
                mutated = self.mutated_workflow()
                run_step = tool.step(
                    mutated["jobs"]["windows"],
                    "Run the operating-system-specific tests",
                )
                if key == "env":
                    old = "steps.native-cache.outputs." + old
                    values = run_step["env"]
                    key = "NATIVE_CACHE_HIT"
                else:
                    values = run_step
                self.assertIn(old, values[key])
                values[key] = values[key].replace(old, new)
                self.assert_rejected(mutated, "Windows test")

    def test_display_names_are_invariants(self):
        for name in ("core", "windows", "linux"):
            with self.subTest(name=name):
                mutated = self.mutated_workflow()
                del mutated["jobs"][name]["name"]
                self.assert_rejected(mutated, f"{name} display name")

    def test_the_core_runs_on_any_system(self):
        mutations = (
            ("Run the core tests", "shell", "pwsh", "shell"),
            ("Test the added-lines report script", "shell", None, "shell"),
            ("Setup MSBuild", "if", workflow_core.FULL_RUN, "runner.os"),
            (
                "Test the coverage floor tool",
                "run",
                "python3 -B tools/test_coverage_floor.py",
                "python3",
            ),
        )
        for name, key, value, expected in mutations:
            with self.subTest(name=name):
                mutated = self.mutated_workflow()
                tool.step(mutated["jobs"]["core"], name)[key] = value
                self.assert_rejected(mutated, expected)
        mutated = self.mutated_workflow()
        mutated["jobs"]["core"]["runs-on"] = "ubuntu-latest"
        self.assert_rejected(mutated, "core runner label")

    def test_the_core_test_run_is_an_invariant(self):
        mutations = (
            ("Run the core tests", "(--coverage)", "()", "core test command"),
            (
                "Run the core tests",
                "scripts/run-tests-core.sh",
                "scripts/run-tests-linux.sh",
                "core test command",
            ),
            ("Fail on a skipped core test", "skipped", "passed", "skipped-test check"),
        )
        for name, old, new, expected in mutations:
            with self.subTest(name=name, old=old):
                mutated = self.mutated_workflow()
                item = tool.step(mutated["jobs"]["core"], name)
                self.assertIn(old, item["run"])
                item["run"] = item["run"].replace(old, new)
                self.assert_rejected(mutated, expected)

    def test_the_core_shares_the_satellites_cache_entries(self):
        for system in ("Windows", "Linux"):
            with self.subTest(system=system):
                mutated = self.mutated_workflow()
                cache = tool.step(
                    mutated["jobs"]["core"],
                    f"Cache the native build output ({system})",
                )
                cache["with"]["path"] = "elsewhere"
                self.assert_rejected(mutated, f"{system} native cache entry")

    def test_exactly_the_core_posts_advisory_coverage(self):
        mutated = self.mutated_workflow()
        status = tool.step(mutated["jobs"]["core"], "Post advisory coverage status")
        mutated["jobs"]["windows"]["steps"].append(copy.deepcopy(status))
        self.assert_rejected(mutated, "advisory coverage publishers")
        for old in ("always() && ", " || (github.event_name == 'push'"):
            with self.subTest(old=old):
                mutated = self.mutated_workflow()
                status = tool.step(
                    mutated["jobs"]["core"], "Post advisory coverage status"
                )
                self.assertIn(old, status["if"])
                status["if"] = status["if"].replace(old, " && (")
                self.assert_rejected(mutated, "always()")

    def test_each_portable_job_keeps_its_runner_label(self):
        labels = [(name, "ubuntu-latest") for name in workflow_core.LIGHT_JOBS]
        labels += [
            (name, "platform-agnostic-light") for name in workflow_core.LINUX_HELD_JOBS
        ]
        for job_name, wrong_label in labels:
            with self.subTest(job_name=job_name):
                mutated = self.mutated_workflow()
                mutated["jobs"][job_name]["runs-on"] = wrong_label
                self.assert_rejected(mutated, f"{job_name} runner label")

    def test_the_portable_jobs_stay_portable(self):
        mutations = (
            (
                "docs",
                "Restore, build and run agent instruction tests (managed only)",
                "shell",
                None,
                "shell",
            ),
            (
                "nightly-alert",
                "File, update or close the nightly failure issue",
                "run",
                "python3 -B tools/nightly_alert_issue.py",
                "python3",
            ),
            ("coverage-floor", "Select the host Python", "run", "true", "host Python"),
        )
        for job_name, name, key, value, expected in mutations:
            with self.subTest(job_name=job_name, name=name):
                mutated = self.mutated_workflow()
                tool.step(mutated["jobs"][job_name], name)[key] = value
                self.assert_rejected(mutated, expected)

    def test_added_lines_and_timings_follow_the_core(self):
        mutated = self.mutated_workflow()
        mutated["jobs"]["added-lines"]["needs"] = ["windows"]
        self.assert_rejected(mutated, "['core']")
        mutated = self.mutated_workflow()
        report = tool.step(
            mutated["jobs"]["core"], "Write test timings even if tests failed"
        )
        report["env"]["JOB_CONTEXT"] = "core"
        self.assert_rejected(mutated, "Test (core)")

    def test_the_macos_workflow_stays_off_pull_requests_and_pushes(self):
        for trigger in ("pull_request", "push"):
            with self.subTest(trigger=trigger):
                mutated = copy.deepcopy(self.macos_workflow)
                # PyYAML reads the key "on" as True.
                mutated[True if True in mutated else "on"][trigger] = None
                failures = self.check(macos_workflow=mutated)
                self.assertTrue(
                    any("macOS triggers" in failure for failure in failures), failures
                )

    def test_the_macos_alert_is_pinned(self):
        def drop_switch(jobs):
            alert = jobs["macos-alert"]
            alert["if"] = alert["if"].replace("vars.MACOS_CI == 'on' && ", "")

        def alert_step(jobs):
            return tool.step(
                jobs["macos-alert"],
                "File, update or close the macOS nightly failure issue",
            )

        mutations = (
            ("macOS jobs", lambda jobs: jobs.pop("macos-alert")),
            ("macOS alert condition", drop_switch),
            ("macOS alert needs", lambda jobs: jobs["macos-alert"].pop("needs")),
            (
                "macOS alert runner label",
                lambda jobs: jobs["macos-alert"].update({"runs-on": "macos-latest"}),
            ),
            (
                "macOS alert command",
                lambda jobs: alert_step(jobs).update(
                    {"run": "python3 -B tools/nightly_alert_issue.py"}
                ),
            ),
        )
        for expected, mutate in mutations:
            with self.subTest(expected=expected):
                mutated = copy.deepcopy(self.macos_workflow)
                mutate(mutated["jobs"])
                failures = self.check(macos_workflow=mutated)
                self.assertTrue(
                    any(expected in failure for failure in failures), failures
                )


if __name__ == "__main__":
    unittest.main()
