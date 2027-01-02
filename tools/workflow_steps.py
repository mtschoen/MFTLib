import re


def step(container, name):
    return next((item for item in container["steps"] if item.get("name") == name), {})


def command(item):
    return item.get("run", "")


def at(jobs, job_name, step_name):
    return step(jobs[job_name], step_name)


def detector_index(job):
    return next(
        (
            index
            for index, item in enumerate(job["steps"])
            if item.get("id") == "changed-files"
        )
    )


EXPECTED_GUARDS = {
    "core": {
        "Install the workflow parser prerequisite": "run_preflight_tests",
        "Test the CI preflight dispatcher": "run_preflight_tests",
        "Test the core test entry point": "run_core_tools",
        "Test the skipped-test check": "run_core_tools",
        "Test the advisory coverage status": "run_core_tools",
        "Test summary report generator": "run_generate_test_report",
        "Test the coverage decrease tool": "run_generate_test_report",
        "Test the coverage floor tool": "run_generate_test_report",
        "Test the coverage combiner": "run_generate_test_report",
        "Test the nightly alert script": "run_nightly_alert",
        "Test the verified-tree lookup": "run_verified_tree",
        "Test the added-lines report script": "run_added_lines",
        "Test query instrumentation TRX validation": "skip_build",
        "Setup MSBuild": "skip_build",
        "Cache the native build output (Windows)": "skip_build",
        "Cache the native build output (Linux)": "skip_build",
        "Fetch pinned timing reporter": "skip_build",
        "Stamp job start": "skip_build",
        "Run the core tests": "skip_build",
        "Fail on a skipped core test": "skip_build",
        "Write test timings even if tests failed": "skip_build",
        "Upload test timings": "skip_build",
        "Post advisory coverage status": "skip_build",
        "Upload pull request coverage artifact": "skip_build",
    },
    "windows": {
        "Setup MSBuild": "skip_build",
        "Test the post-clean verification script": "run_preflight_tests",
        "Test Windows build script": "run_build_script",
        "Test init.ps1 in process (Pester)": "run_init_pester",
        "Test pinned aislop checkout gate": "run_aislop_tests",
        "Test coverage status guard": "run_coverage_status",
        "Test shared coverage child runner": "run_coverage_child",
        "Test offline release guards": "run_release_offline",
        "Test benchmark report tooling": "run_benchmark_report",
        "Cache the native build output": "skip_build",
        "Run the operating-system-specific tests": "skip_build",
        "Run query instrumentation tests": "skip_build",
        "Smoke Windows NuGet native resolution": "skip_build",
        "Verify Windows build leaves tracked files clean": "skip_build",
        "Verify post-clean initialization (destructive)": "skip_build",
    },
    "linux": {
        "Test the consumer sync script": "run_sync",
        "Test the native build cache": "run_native_build_cache",
        "Test the benchmark report workflow": "run_benchmark_report",
        "Test Linux init": "run_init",
        "Verify Linux init Release x64 output": "run_init",
        "Cache the native Release library": "skip_build",
        "Run the operating-system-specific tests": "skip_build",
        "Run query instrumentation tests": "skip_build",
    },
    "linux-package": {
        "Test Linux native acceptance checks": "run_linux_package_tests",
        "Cache the native Release library": "skip_build",
        "Build the Release library and run the managed Smoke tier": "skip_build",
        "Check the library": "skip_build",
        "Smoke test the package": "skip_build",
        "Upload library artifact": "skip_build",
    },
    "docs": {
        "Restore, build and run agent instruction tests (managed only)": "pin_only"
    },
}
EXPECTED_CONDITIONS = {
    "core": "github.event_name == 'pull_request' || github.event_name == 'push'",
    "windows": "vars.WINDOWS_CI != 'off' && (github.event_name == 'pull_request' || github.event_name == 'push')",
    "linux": "vars.LINUX_CI != 'off' && (github.event_name == 'pull_request' || github.event_name == 'push')",
    "windows-coverage": "vars.WINDOWS_CI != 'off' && ((github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch')",
    "windows-debug": "vars.WINDOWS_CI != 'off' && ((github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch')",
    "linux-coverage": "(github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch'",
    "docs": "(github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')",
    "linux-package": "vars.LINUX_CI != 'off' && (github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')",
    "report-guard": "github.event_name == 'pull_request'",
    "added-lines": "always() && github.event_name == 'pull_request' && needs.core.result != 'skipped'",
    "publish-report": "always() && !cancelled() && needs.linux-coverage.result == 'success' && (needs.windows-coverage.result == 'success' || needs.windows-coverage.result == 'skipped') && github.ref == 'refs/heads/main' && ((github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch')",
    "coverage-floor": "always() && !cancelled() && needs.linux-coverage.result == 'success' && (needs.windows-coverage.result == 'success' || needs.windows-coverage.result == 'skipped') && ((github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch')",
    "nightly-alert": "always() && github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off' && github.ref == 'refs/heads/main'",
}


def classify_guard(item):
    condition = item.get("if", "")
    if "steps.changed-files.outputs.skip_build != 'true'" in condition:
        guard = "skip_build"
    elif (
        condition
        == "steps.changed-files.outputs.pin_only != 'true' && steps.changed-files.outputs.verified_run == ''"
    ):
        guard = "pin_only"
    else:
        match = re.fullmatch(
            "steps\\.changed-files\\.outputs\\.(run_[a-z_]+) != 'false'", condition
        )
        guard = match.group(1) if match else "unguarded"
    if (
        item.get("name", "").startswith(("Upload", "Post advisory coverage status"))
        and "always()" not in condition
    ):
        guard += " without always()"
    return guard


def check_step_guards(checks, jobs, adapter_source, classifier_source):
    equal, contains, expect = (checks.equal, checks.contains, checks.expect)
    for name, expected in EXPECTED_GUARDS.items():
        steps = jobs[name]["steps"]
        actual = {
            item["name"]: classify_guard(item)
            for item in steps[detector_index(jobs[name]) + 1 :]
        }
        equal(expected, actual)
    contains(adapter_source, "run_${scope//-/_}=$value")
    scopes = re.search(
        r"changed_files_all_path_scopes=\(\s*(.*?)\)", classifier_source, re.DOTALL
    )
    expect(scopes is not None, "Changed-file scope list is missing")
    emitted = {"skip_build", "pin_only"}
    if scopes:
        emitted |= {
            f"run_{scope.replace('-', '_')}" for scope in scopes.group(1).split()
        }
    for guards in EXPECTED_GUARDS.values():
        for guard in guards.values():
            expect(guard in emitted, f"Guard output {guard} is not emitted")


def check_special_steps(checks, jobs):
    equal = checks.equal
    package_steps = jobs["linux-package"]["steps"][1:]
    scoped = [
        item
        for item in package_steps
        if "steps.changed-files.outputs.skip_build != 'true' && steps.changed-files.outputs.run_linux_package_build != 'false'"
        in item.get("if", "")
    ]
    equal(5, len(scoped))
    equal(
        5,
        sum(
            "steps.changed-files.outputs.skip_build" in item.get("if", "")
            for item in package_steps
        ),
    )
    setup = at(jobs, "windows", "Setup MSBuild")
    equal(
        "steps.changed-files.outputs.skip_build != 'true' || steps.changed-files.outputs.verified_run != ''",
        setup.get("if"),
    )
    clean = at(jobs, "windows", "Verify Windows build leaves tracked files clean")
    equal(
        "steps.changed-files.outputs.skip_build != 'true' && github.event_name == 'push' && startsWith(github.ref, 'refs/heads/pr-crew/merge-train/')",
        clean.get("if"),
    )
    post_clean = at(jobs, "windows", "Verify post-clean initialization (destructive)")
    equal(
        "github.event_name == 'push' && github.ref == 'refs/heads/main' && (steps.changed-files.outputs.skip_build != 'true' || steps.changed-files.outputs.verified_run != '')",
        post_clean.get("if"),
    )
    equal(
        "pwsh -NoProfile -File scripts/ci-post-clean-destructive.ps1",
        command(post_clean),
    )


def check_remaining_jobs(checks, jobs):
    equal, contains = (checks.equal, checks.contains)
    floor = jobs["coverage-floor"]
    equal(["windows-coverage", "linux-coverage"], floor.get("needs"))
    floor_command = command(step(floor, "Fail on a figure below its threshold"))
    for fragment in (
        "skipped) windows_arguments=(--windows-skipped)",
        '"$PYTHON_COMMAND" -B tools/coverage_floor.py --floors tools/nightly-coverage-floors.json',
    ):
        contains(floor_command, fragment)
    contains(floor["outputs"].get("failures", ""), "steps.floor.outputs.failures")
    alert = jobs["nightly-alert"]
    equal(
        [
            "windows-coverage",
            "windows-debug",
            "linux-coverage",
            "coverage-floor",
            "docs",
            "linux-package",
            "publish-report",
        ],
        alert.get("needs"),
    )
    alert_step = step(alert, "File, update or close the nightly failure issue")
    equal('"$PYTHON_COMMAND" -B tools/nightly_alert_issue.py', command(alert_step))
    for name, value in {
        "GITEA_TOKEN": "secrets.CI_REPORT_TOKEN",
        "FLOOR_FAILURES": "needs.coverage-floor.outputs.failures",
        "RESULTS": "windows-debug=${{ needs.windows-debug.result }}",
    }.items():
        contains(alert_step["env"].get(name, ""), value)
    contains(
        alert_step["env"].get("RESULTS", ""),
        "coverage-floor=${{ needs.coverage-floor.result }}",
    )
    publish = jobs["publish-report"]
    equal(["windows-coverage", "linux-coverage"], publish.get("needs"))
    equal(
        "needs.windows-coverage.result == 'success'",
        step(publish, "Download the Windows coverage artifact").get("if"),
    )
    equal(
        "bash scripts/publish-test-report-summary.sh",
        command(step(publish, "Generate the summary from the downloaded artifacts")),
    )


def check_macos_workflow(checks, workflow):
    equal = checks.equal
    triggers = workflow[True] if True in workflow else workflow["on"]
    # A pull request or push trigger would post a status that branch protection requires.
    equal(["schedule", "workflow_dispatch"], sorted(triggers), "macOS triggers")
    equal(["test-macos", "macos-alert"], list(workflow["jobs"]), "macOS jobs")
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
    check_macos_alert(checks, workflow["jobs"].get("macos-alert", {"steps": []}))


def check_macos_alert(checks, alert):
    equal = checks.equal
    equal(["test-macos"], alert.get("needs"), "macOS alert needs")
    # Without the MACOS_CI switch a skipped test job would close an open alert issue.
    equal(
        "always() && github.event_name == 'schedule' && vars.MACOS_CI == 'on' && vars.NIGHTLY_CI != 'off' && github.ref == 'refs/heads/main'",
        alert.get("if"),
        "macOS alert condition",
    )
    equal("platform-agnostic-light", alert.get("runs-on"), "macOS alert runner label")
    equal(
        'bash scripts/run-tests-core.sh --host-environment >> "$GITHUB_ENV"',
        command(step(alert, "Select the host Python")),
        "macOS alert host Python",
    )
    alert_step = step(alert, "File, update or close the macOS nightly failure issue")
    equal(
        '"$PYTHON_COMMAND" -B tools/nightly_alert_issue.py macos',
        command(alert_step),
        "macOS alert command",
    )
    environment = alert_step.get("env", {})
    equal(
        "${{ secrets.CI_REPORT_TOKEN }}",
        environment.get("GITEA_TOKEN"),
        "macOS alert token",
    )
    equal(
        "test-macos=${{ needs.test-macos.result }}",
        environment.get("RESULTS"),
        "macOS alert results",
    )
