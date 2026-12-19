import copy
import importlib.util
import unittest
from pathlib import Path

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

    def check(self, workflow=None, cache_action=None):
        return tool.check(
            self.workflow if workflow is None else workflow,
            self.cache_action if cache_action is None else cache_action,
            self.scanner_config,
            self.adapter_source,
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
        self.assertEqual([], self.check(renamed))

    def test_debug_inspection_must_include_every_scanner_project(self):
        mutated = self.mutated_workflow()
        inspect_step = tool.step(
            mutated["jobs"]["windows-debug"],
            "Inspect the Debug build (JetBrains InspectCode)",
        )
        inspect_step["run"] = inspect_step["run"].replace("MFTLib.Tests;", "")
        self.assertTrue(any("project" in failure for failure in self.check(mutated)))

    def test_job_conditions_are_invariants(self):
        for name in ("windows", "linux", "docs"):
            with self.subTest(name=name):
                mutated = self.mutated_workflow()
                mutated["jobs"][name]["if"] = "true"
                self.assertTrue(any(name in failure for failure in self.check(mutated)))

    def test_step_guard_regressions_are_invariants(self):
        mutations = (
            ("windows", "Setup MSBuild", "if", "true", "skip_build"),
            (
                "linux",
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

    def test_windows_cache_and_main_coverage_arguments_are_invariants(self):
        mutated = self.mutated_workflow()
        run_step = tool.step(mutated["jobs"]["windows"], "Run tests")
        run_step["run"] = run_step["run"].replace(
            "if ($env:NATIVE_CACHE_HIT -eq 'true') { $testArguments += '-NativeOutputSupplied' }",
            "",
        )
        run_step["run"] = run_step["run"].replace(
            "if ($env:NO_COVERAGE -eq 'true') { $testArguments += '-NoCoverage' }", ""
        )
        self.assertTrue(
            any("Windows test" in failure for failure in self.check(mutated))
        )


if __name__ == "__main__":
    unittest.main()
