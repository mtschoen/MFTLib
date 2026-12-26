"""Check test.yml's CI contract through parsed YAML, not source layout."""

import argparse
import re
from pathlib import Path

import workflow_core
import workflow_steps
import yaml

ENCODING = "utf-8"


def step(container, name):
    return next((item for item in container["steps"] if item.get("name") == name), {})


def command(item):
    return item.get("run", "")


def at(jobs, job_name, step_name):
    return step(jobs[job_name], step_name)


def run(jobs, job_name, step_name):
    return command(at(jobs, job_name, step_name))


def identified(job, identifier):
    return next(item for item in job["steps"] if item.get("id") == identifier)


def detector_index(job):
    return next(
        (
            index
            for index, item in enumerate(job["steps"])
            if item.get("id") == "changed-files"
        )
    )


class Checks:
    def __init__(self):
        self.failures = []

    def expect(self, condition, message):
        if not condition:
            self.failures.append(message)

    def equal(self, expected, actual, message=""):
        prefix = f"{message}: " if message else ""
        self.expect(
            expected == actual, f"{prefix}expected {expected!r}, got {actual!r}"
        )

    def contains(self, text, fragment, message=""):
        prefix = f"{message}: " if message else ""
        self.expect(fragment in text, f"{prefix}missing {fragment!r}")

    def absent(self, text, fragment, message=""):
        prefix = f"{message}: " if message else ""
        self.expect(fragment not in text, f"{prefix}unexpected {fragment!r}")


def check_changed_files(checks, jobs):
    equal, expect, absent = (checks.equal, checks.expect, checks.absent)
    windows_steps = jobs["windows"]["steps"]
    detector = next(
        (
            index
            for index, item in enumerate(windows_steps)
            if item.get("id") == "changed-files"
        )
    )
    before_detection = {"windows": {"steps": windows_steps[:detector]}}
    equal(
        "pwsh -NoProfile -File scripts/test-script-syntax.ps1",
        run(before_detection, "windows", "Parse every maintained script"),
    )
    equal(
        "pwsh -NoProfile -File scripts/script-syntax.tests.ps1",
        run(before_detection, "windows", "Test script syntax gate"),
    )
    expect(
        all("if" not in item for item in windows_steps[:detector]),
        "Windows steps before changed-files must be unconditional",
    )
    equal(
        "bash scripts/check-linux-native.tests.sh",
        run(jobs, "linux-package", "Test Linux native acceptance checks"),
    )
    for name in ("core", "windows", "linux", "linux-package"):
        job = jobs[name]
        detector_steps = [
            item for item in job["steps"] if item.get("id") == "changed-files"
        ]
        equal(1, len(detector_steps))
        equal(
            1,
            sum(
                "bash scripts/ci-changed-files.sh" in command(item)
                for item in job["steps"]
            ),
        )
        for obsolete in ("check_files()", "git fetch", "git diff", "-notmatch"):
            absent(str(job), obsolete)
        if name == "core":
            continue
        package_guard = (
            " && steps.changed-files.outputs.run_linux_package_build != 'false'"
            if name == "linux-package"
            else ""
        )
        cache = identified(job, "native-cache")
        equal("native-cache", cache.get("id"))
        equal(True, cache.get("continue-on-error"))
        equal(
            "steps.changed-files.outputs.skip_build != 'true'" + package_guard,
            cache.get("if"),
        )
        equal("./.gitea/actions/native-build-cache", cache.get("uses"))


def check_coverage_jobs(checks, jobs):
    equal, contains, absent = (checks.equal, checks.contains, checks.absent)
    for name in ("windows-coverage", "linux-coverage"):
        absent(str(jobs[name]), "changed-files")
        cache = identified(jobs[name], "native-cache")
        equal(True, cache.get("continue-on-error"))
        equal("./.gitea/actions/native-build-cache", cache.get("uses"))
    coverage_run = run(jobs, "windows-coverage", "Run coverage")
    for fragment in (
        "guarded-child.ps1",
        "-TargetScript 'scripts/run-coverage.ps1'",
        "'-NonInteractive'",
        "-GuardMinutes 20",
        "exit $LASTEXITCODE",
    ):
        contains(coverage_run, fragment)
    native = run(jobs, "windows-coverage", "Measure native coverage")
    contains(
        native,
        "'-TestFilter', 'TestCategory!=RequiresAdmin'",
        "Windows native coverage selection",
    )
    absent(
        str(jobs["windows-coverage"]),
        "DumpParseNativeTests",
        "Windows native coverage class filter",
    )
    upload = at(jobs, "windows-coverage", "Upload coverage artifact")
    contains(
        upload["with"]["path"],
        "native-coverage.cobertura.xml",
        "Windows native coverage artifact",
    )
    linux_run = run(jobs, "linux-coverage", "Run coverage")
    contains(linux_run, "bash scripts/coverage-linux.sh")
    contains(linux_run, "steps.native-cache.outputs.outcome == 'success'")
    equal(
        "bash scripts/coverage-linux.sh --query-instrumentation-only",
        run(jobs, "linux-coverage", "Run query instrumentation tests"),
    )


def check_debug_job(checks, job, scanner_config):
    equal, contains, absent, expect = (
        checks.equal,
        checks.contains,
        checks.absent,
        checks.expect,
    )
    equal("windows-latest", job["runs-on"])
    absent(str(job), "changed-files")
    build = step(job, "Build Debug (native and managed)")
    contains(command(build), 'scripts/build-windows.ps1" -Configuration Debug')
    equal(1, sum("build-windows.ps1" in command(item) for item in job["steps"]))
    test_command = command(step(job, "Run the Debug tests"))
    for fragment in (
        "dotnet test MFTLib.Tests/MFTLib.Tests.csproj -c Debug -p:Platform=x64 --no-build",
        "--filter 'TestCategory!=RequiresAdmin'",
        "--blame-hang-timeout 15m",
        "-p:CollectCoverage=false",
    ):
        contains(test_command, fragment)
    for forbidden in (
        "TestCategory=Smoke",
        "TestCategory!=DumpFile",
        "FullyQualifiedName",
        "CollectCoverage=true",
    ):
        absent(test_command, forbidden)
    inspection = step(job, "Inspect the Debug build (JetBrains InspectCode)")
    equal("always() && steps.debug-build.outcome == 'success'", inspection.get("if"))
    inspect_command = command(inspection)
    for fragment in (
        "jb inspectcode MFTLib.sln",
        "--swea --no-build --no-updates",
        "--properties=Configuration=Debug;Platform=x64",
        "[xml]",
        "Get-Content -Raw",
    ):
        contains(inspect_command, fragment)
    project_argument = re.search("--project=\\$[A-Za-z_][A-Za-z0-9_]*", inspect_command)
    expect(project_argument is not None, "Debug inspection project argument is missing")
    if project_argument:
        projects = inspect_command.split(project_argument.group(0), 1)[0]
        assignment = re.search(
            "=\\s*'([^']+)'[^\\n]*\\n[^\\n]*jb inspectcode", projects
        )
        expect(assignment is not None, "Debug inspection project list is missing")
        if assignment:
            expected = (
                scanner_config["lint"]["csharp"]["jbProjects"]
                + ";"
                + scanner_config["lint"]["cpp"]["jbProjects"]
            )
            equal(expected, assignment.group(1), "Debug inspection projects")


def check_native_cache(checks, workflow, cache_action):
    equal, contains, absent = (checks.equal, checks.contains, checks.absent)
    key = step(cache_action["runs"], "Compute the native build cache key")
    restore = step(cache_action["runs"], "Cache the native build output")
    equal("native-key", key.get("id"))
    equal(True, key.get("continue-on-error"))
    equal("bash", key.get("shell"))
    contains(
        command(key), 'bash scripts/native-build-cache-key.sh "$NATIVE_CACHE_FLAVOR"'
    )
    equal("native-cache", restore.get("id"))
    equal(True, restore.get("continue-on-error"))
    equal(
        "steps.native-key.outcome == 'success' && steps.native-key.outputs.key != ''",
        restore.get("if"),
    )
    equal("actions/cache@v4", restore.get("uses"))
    absent(str(restore.get("with", {})), "restore-keys")
    cache_uses = [
        item
        for job in workflow["jobs"].values()
        for item in job["steps"]
        if item.get("uses") == "./.gitea/actions/native-build-cache"
    ]
    equal(7, len(cache_uses))
    direct_uses = [
        item
        for job in workflow["jobs"].values()
        for item in job["steps"]
        if str(item.get("uses", "")).startswith("actions/cache@")
    ]
    equal(0, len(direct_uses))
    absent(str(workflow), "~/.nuget/packages")


def check_ordinary_jobs(checks, jobs):
    equal, contains, absent = (checks.equal, checks.contains, checks.absent)
    windows = jobs["windows"]
    run_tests = step(windows, "Run the operating-system-specific tests")
    run_command = command(run_tests)
    for fragment in (
        "@('-NoProfile', '-File', 'scripts/run-tests.ps1', '-Selection', 'OsSpecific', '-NoCoverage')",
        "if ($env:NATIVE_CACHE_HIT -eq 'true') { $testArguments += '-NativeOutputSupplied' }",
        "& pwsh @testArguments",
        "exit $LASTEXITCODE",
    ):
        contains(run_command, fragment, "Windows test command")
    equal(
        "${{ steps.native-cache.outputs.outcome == 'success' && steps.native-cache.outputs.cache-hit == 'true' }}",
        run_tests["env"].get("NATIVE_CACHE_HIT"),
        "Windows test native cache input",
    )
    absent(str(windows), "run-coverage.ps1")
    absent(str(windows), "native-coverage.ps1", "Windows ordinary native coverage")
    absent(str(windows), "reportgenerator")
    linux = jobs["linux"]
    linux_run = command(step(linux, "Run the operating-system-specific tests"))
    contains(linux_run, "bash scripts/run-tests-linux.sh --selection os-specific ")
    contains(linux_run, "steps.native-cache.outputs.outcome == 'success'")
    equal(
        "bash scripts/coverage-linux.sh --query-instrumentation-only --release-native",
        command(step(linux, "Run query instrumentation tests")),
    )
    equal(
        1,
        sum(
            "bash scripts/coverage-linux.sh" in command(item) for item in linux["steps"]
        ),
    )
    contains(
        run(jobs, "core", "Test summary report generator"),
        "-B tools/test_generate_test_report.py",
    )
    contains(
        run(jobs, "core", "Test the CI preflight dispatcher"),
        "bash scripts/ci-preflight.tests.sh",
    )
    contains(
        command(step(windows, "Test init.ps1 in process (Pester)")),
        "pwsh -NoProfile -File scripts/test-init-pester.ps1",
    )
    contains(
        command(
            step(windows, "Determine changed files (docs-only or pin-only early exit)")
        ),
        "if ($LASTEXITCODE -ne 0)",
    )
    absent(str(windows), "git clean")
    docs = jobs["docs"]
    equal(1, sum(item.get("id") == "changed-files" for item in docs["steps"]))
    equal(
        1,
        sum(
            "bash scripts/ci-changed-files.sh" in command(item)
            for item in docs["steps"]
        ),
    )
    equal(
        "bash scripts/test-agent-instructions.sh",
        command(
            step(docs, "Restore, build and run agent instruction tests (managed only)")
        ),
    )
    absent(str(docs), "skip_build")


def check_macos_workflow(checks, workflow):
    equal = checks.equal
    triggers = workflow[True] if True in workflow else workflow["on"]
    # A pull request or push trigger would post a status that branch protection requires.
    equal(["schedule", "workflow_dispatch"], sorted(triggers), "macOS triggers")
    equal(["test-macos"], list(workflow["jobs"]), "macOS jobs")
    job = workflow["jobs"]["test-macos"]
    equal("Test (macOS)", job.get("name"), "macOS job name")
    equal("macos-latest", job.get("runs-on"), "macOS runner label")
    equal(
        "vars.MACOS_CI == 'on' && (github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')",
        job.get("if"),
        "macOS job condition",
    )
    equal(
        "bash scripts/run-tests-macos.sh",
        command(step(job, "Run every test")),
        "macOS test command",
    )
    equal(
        "bash scripts/run-tests-macos.sh --dump-file --native-output-supplied",
        command(step(job, "Run the DumpFile tests")),
        "macOS DumpFile command",
    )


def check(
    workflow,
    cache_action,
    scanner_config,
    adapter_source,
    classifier_source,
    macos_workflow,
):
    checks = Checks()
    equal, expect = (checks.equal, checks.expect)
    jobs = workflow["jobs"]
    check_macos_workflow(checks, macos_workflow)
    check_changed_files(checks, jobs)
    check_coverage_jobs(checks, jobs)
    check_debug_job(checks, jobs["windows-debug"], scanner_config)
    check_native_cache(checks, workflow, cache_action)
    workflow_steps.check_step_guards(checks, jobs, adapter_source, classifier_source)
    check_ordinary_jobs(checks, jobs)
    workflow_steps.check_special_steps(checks, jobs)
    workflow_core.check_core(checks, jobs)
    workflow_steps.check_remaining_jobs(checks, jobs)
    for name, condition in workflow_steps.EXPECTED_CONDITIONS.items():
        equal(condition, jobs[name].get("if"), f"{name} job condition")
    for job in workflow["jobs"].values():
        expect(
            "paths" not in job and "paths-ignore" not in job,
            "Workflow jobs must not use path filters",
        )
    triggers = workflow[True] if True in workflow else workflow["on"]
    for trigger in triggers.values():
        expect(
            not isinstance(trigger, dict)
            or ("paths" not in trigger and "paths-ignore" not in trigger),
            "Workflow triggers must not use path filters",
        )
    return checks.failures


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "root", nargs="?", type=Path, default=Path(__file__).resolve().parent.parent
    )
    arguments = parser.parse_args()
    root = arguments.root
    workflow = yaml.safe_load(
        (root / ".gitea/workflows/test.yml").read_text(encoding=ENCODING)
    )
    macos_workflow = yaml.safe_load(
        (root / ".gitea/workflows/macos-tests.yml").read_text(encoding=ENCODING)
    )
    cache_action = yaml.safe_load(
        (root / ".gitea/actions/native-build-cache/action.yml").read_text(
            encoding=ENCODING
        )
    )
    scanner_config = yaml.safe_load(
        (root / ".aislop/config.yml").read_text(encoding=ENCODING)
    )
    adapter_source = (root / "scripts/ci-changed-files.sh").read_text(encoding=ENCODING)
    classifier_source = (root / "scripts/changed-files.sh").read_text(encoding=ENCODING)
    failures = check(
        workflow,
        cache_action,
        scanner_config,
        adapter_source,
        classifier_source,
        macos_workflow,
    )
    for failure in failures:
        print(f"FAIL: {failure}")
    print(f"check_workflow.py: {len(failures)} failures")
    return bool(failures)


if __name__ == "__main__":
    raise SystemExit(main())
