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
    "windows": {
        "Setup MSBuild": "skip_build",
        "Install the workflow parser prerequisite": "run_preflight_tests",
        "Test the CI preflight dispatcher": "run_preflight_tests",
        "Test Windows build script": "run_build_script",
        "Test init.ps1 in process (Pester)": "run_init_pester",
        "Test pinned aislop checkout gate": "run_aislop_tests",
        "Test coverage status guard": "run_coverage_status",
        "Test shared coverage child runner": "run_coverage_child",
        "Test offline release guards": "run_release_offline",
        "Test benchmark report tooling": "run_benchmark_report",
        "Cache the native build output": "skip_build",
        "Run tests": "skip_build",
        "Run query instrumentation tests": "skip_build",
        "Smoke Windows NuGet native resolution": "skip_build",
        "Post advisory coverage status": "skip_build",
        "Upload pull request coverage artifact": "skip_build",
        "Verify Windows build leaves tracked files clean": "skip_build",
        "Verify post-clean initialization (destructive)": "skip_build",
    },
    "linux": {
        "Test the consumer sync script": "run_sync",
        "Test the CI preflight dispatcher": "run_preflight_tests",
        "Test the native build cache": "run_native_build_cache",
        "Test the benchmark report workflow": "run_benchmark_report",
        "Test summary report generator": "run_generate_test_report",
        "Test the coverage decrease tool": "run_generate_test_report",
        "Test the coverage floor tool": "run_generate_test_report",
        "Test the coverage combiner": "run_generate_test_report",
        "Test the nightly alert script": "run_nightly_alert",
        "Test the verified-tree lookup": "run_verified_tree",
        "Test the added-lines report script": "run_added_lines",
        "Test Linux init": "run_init",
        "Verify Linux init Release x64 output": "run_init",
        "Cache the native Release library": "skip_build",
        "Fetch pinned timing reporter": "skip_build",
        "Stamp job start": "skip_build",
        "Run tests": "skip_build",
        "Write test timings even if tests failed": "skip_build",
        "Upload test timings": "skip_build",
        "Test query instrumentation TRX validation": "skip_build",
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
    "windows": "vars.WINDOWS_CI != 'off' && (github.event_name == 'pull_request' || github.event_name == 'push')",
    "linux": "github.event_name == 'pull_request' || github.event_name == 'push'",
    "windows-coverage": "vars.WINDOWS_CI != 'off' && ((github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch')",
    "windows-debug": "vars.WINDOWS_CI != 'off' && ((github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch')",
    "linux-coverage": "(github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch'",
    "docs": "(github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')",
    "linux-package": "(github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')",
    "report-guard": "github.event_name == 'pull_request'",
    "added-lines": "always() && github.event_name == 'pull_request' && needs.windows.result != 'skipped'",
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
    equal, contains = (checks.equal, checks.contains)
    linux = jobs["linux"]
    detector = step(linux, "Determine changed files (docs-only or pin-only early exit)")
    contains(detector["env"].get("TIMING_REPORT_SHA", ""), "vars.TIMING_REPORT_SHA")
    timing_fetch = step(linux, "Fetch pinned timing reporter")
    equal("timing_fetch", timing_fetch.get("id"))
    equal(
        "github.event_name == 'push' && github.ref == 'refs/heads/main' && steps.changed-files.outputs.skip_build != 'true'",
        timing_fetch.get("if"),
    )
    equal(True, timing_fetch.get("continue-on-error"))
    contains(timing_fetch["env"].get("REPORTER_SHA", ""), "vars.TIMING_REPORT_SHA")
    timing_start = step(linux, "Stamp job start")
    equal("timing_start", timing_start.get("id"))
    equal(
        "steps.timing_fetch.outcome == 'success' && steps.changed-files.outputs.skip_build != 'true'",
        timing_start.get("if"),
    )
    timing_report = step(linux, "Write test timings even if tests failed")
    equal("timing_report", timing_report.get("id"))
    equal(
        "always() && steps.timing_start.outcome == 'success' && steps.changed-files.outputs.skip_build != 'true'",
        timing_report.get("if"),
    )
    contains(timing_report["env"].get("JOB_CONTEXT", ""), "github.workflow")
    for fragment in ("--artifact-dir TestResults/linux", "--trx-glob 'tests.trx'"):
        contains(command(timing_report), fragment)
    timing_upload = step(linux, "Upload test timings")
    equal(
        "always() && steps.timing_report.outcome == 'success' && steps.changed-files.outputs.skip_build != 'true'",
        timing_upload.get("if"),
    )
    equal(
        "ChristopherHX/gitea-upload-artifact@81f940d004763f986ba3582c007fd842dd5cb0d7",
        timing_upload.get("uses"),
    )
    equal("ci-timings-linux", timing_upload["with"]["name"])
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
    status = at(jobs, "windows", "Post advisory coverage status")
    equal(
        "always() && steps.changed-files.outputs.skip_build != 'true' && (github.event_name == 'pull_request' || (github.event_name == 'push' && startsWith(github.ref, 'refs/heads/pr-crew/merge-train/')))",
        status.get("if"),
    )
    equal(True, status.get("continue-on-error"))
    upload = at(jobs, "windows", "Upload pull request coverage artifact")
    equal(
        "always() && github.event_name == 'pull_request' && steps.changed-files.outputs.skip_build != 'true'",
        upload.get("if"),
    )
    equal(True, upload.get("continue-on-error"))


def check_remaining_jobs(checks, jobs):
    equal, contains = (checks.equal, checks.contains)
    equal(["windows"], jobs["added-lines"].get("needs"))
    equal("ubuntu-latest", jobs["added-lines"].get("runs-on"))
    floor = jobs["coverage-floor"]
    equal(["windows-coverage", "linux-coverage"], floor.get("needs"))
    floor_command = command(step(floor, "Fail on a figure below its threshold"))
    for fragment in (
        "skipped) windows_arguments=(--windows-skipped)",
        "python3 -B tools/coverage_floor.py --floors tools/nightly-coverage-floors.json",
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
    equal("python3 -B tools/nightly_alert_issue.py", command(alert_step))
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
    equal("ubuntu-latest", publish.get("runs-on"))
    equal(["windows-coverage", "linux-coverage"], publish.get("needs"))
    equal(
        "needs.windows-coverage.result == 'success'",
        step(publish, "Download the Windows coverage artifact").get("if"),
    )
    equal(
        "bash scripts/publish-test-report-summary.sh",
        command(step(publish, "Generate the summary from the downloaded artifacts")),
    )
