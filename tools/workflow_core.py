"""The contract of test.yml's operating-system-neutral `core` job and the names of the jobs beside it."""

from workflow_steps import at, command, step

DISPLAY_NAMES = {
    "core": "Test (core)",
    "windows": "Test (Windows)",
    "linux": "Test (Linux)",
}
FULL_RUN = "steps.changed-files.outputs.skip_build != 'true'"
MAIN_PUSH = "github.event_name == 'push' && github.ref == 'refs/heads/main'"
UPLOAD_ACTION = (
    "ChristopherHX/gitea-upload-artifact@81f940d004763f986ba3582c007fd842dd5cb0d7"
)
CACHE_HITS = " || ".join(
    f"(steps.native-cache-{system}.outputs.outcome == 'success' && steps.native-cache-{system}.outputs.cache-hit == 'true')"
    for system in ("windows", "linux")
)
# The core cache step, its system, and the satellite job and step whose cache entry it shares.
SHARED_CACHES = (
    (
        "Cache the native build output (Windows)",
        "Windows",
        ("windows", "Cache the native build output"),
    ),
    (
        "Cache the native build output (Linux)",
        "Linux",
        ("linux", "Cache the native Release library"),
    ),
)


def check_neutrality(checks, core):
    """No step may need one system unless its condition names that system."""
    checks.equal("platform-agnostic-heavy", core.get("runs-on"), "core runner label")
    for item in core["steps"]:
        name = item.get("name", item.get("uses"))
        if "run" in item:
            checks.equal("bash", item.get("shell"), f"core step '{name}' shell")
            for tool in ("pwsh", "python3 ", "python -"):
                checks.absent(item["run"], tool, f"core step '{name}'")
    setup = step(core, "Setup MSBuild")
    checks.equal(f"runner.os == 'Windows' && {FULL_RUN}", setup.get("if"))
    checks.contains(
        command(step(core, "Install the workflow parser prerequisite")),
        "PyYAML==6.0.3",
        "core PyYAML prerequisite",
    )


def check_caches(checks, jobs):
    for name, system, satellite in SHARED_CACHES:
        cache = at(jobs, "core", name)
        checks.equal(f"native-cache-{system.lower()}", cache.get("id"))
        checks.equal(f"runner.os == '{system}' && {FULL_RUN}", cache.get("if"))
        checks.equal(True, cache.get("continue-on-error"))
        checks.equal("./.gitea/actions/native-build-cache", cache.get("uses"))
        checks.equal(
            at(jobs, *satellite).get("with"),
            cache.get("with"),
            f"core and {system} native cache entry",
        )


def check_test_run(checks, core):
    names = [item.get("name") for item in core["steps"]]
    ordered = [
        "Describe the runner",
        "Determine changed files (docs-only or pin-only early exit)",
        "Setup MSBuild",
        "Run the core tests",
        "Fail on a skipped core test",
        "Post advisory coverage status",
        "Upload pull request coverage artifact",
    ]
    checks.equal(ordered, [name for name in names if name in ordered], "core order")
    run_tests = step(core, "Run the core tests")
    checks.equal("run-tests", run_tests.get("id"))
    environment = run_tests["env"]
    checks.equal(f"${{{{ {CACHE_HITS} }}}}", environment.get("NATIVE_CACHE_HIT"))
    checks.equal(f"${{{{ {MAIN_PUSH} }}}}", environment.get("MAIN_PUSH"))
    for fragment in (
        'if [[ "$NATIVE_CACHE_HIT" == true ]]; then test_arguments+=(--native-output-supplied); fi',
        'if [[ "$MAIN_PUSH" != true ]]; then test_arguments+=(--coverage); fi',
        'bash scripts/run-tests-core.sh "${test_arguments[@]}"',
    ):
        checks.contains(command(run_tests), fragment, "core test command")
    checks.equal(
        '"$PYTHON_COMMAND" -B tools/trx_outcomes.py skipped "$RESULTS_DIRECTORY/tests.trx" tools/core-skipped-tests.txt',
        command(step(core, "Fail on a skipped core test")),
        "skipped-test check",
    )


def check_advisory_coverage(checks, jobs):
    """The merge train waits for this status, so exactly one step posts it, whatever happened before it."""
    status = at(jobs, "core", "Post advisory coverage status")
    checks.equal(
        f"always() && {FULL_RUN} && (github.event_name == 'pull_request' || (github.event_name == 'push' && startsWith(github.ref, 'refs/heads/pr-crew/merge-train/')))",
        status.get("if"),
    )
    checks.equal(True, status.get("continue-on-error"))
    checks.equal("${{ steps.run-tests.outcome }}", status["env"].get("TESTS_OUTCOME"))
    posting = [
        name
        for name, job in jobs.items()
        for item in job["steps"]
        if "tools/post_advisory_coverage.py" in command(item)
    ]
    checks.equal(["core"], posting, "advisory coverage publishers")
    upload = at(jobs, "core", "Upload pull request coverage artifact")
    checks.equal(
        f"always() && github.event_name == 'pull_request' && {FULL_RUN}",
        upload.get("if"),
    )
    checks.equal(True, upload.get("continue-on-error"))
    checks.equal("pull-request-coverage", upload["with"].get("name"))
    checks.equal(
        "${{ steps.host.outputs.results_directory }}/coverage.cobertura.xml",
        upload["with"].get("path"),
    )
    added_lines = jobs["added-lines"]
    checks.equal(["core"], added_lines.get("needs"))
    checks.equal("ubuntu-latest", added_lines.get("runs-on"))


def check_timings(checks, core):
    detector = step(core, "Determine changed files (docs-only or pin-only early exit)")
    checks.contains(
        detector["env"].get("TIMING_REPORT_SHA", ""), "vars.TIMING_REPORT_SHA"
    )
    fetch = step(core, "Fetch pinned timing reporter")
    checks.equal("timing_fetch", fetch.get("id"))
    checks.equal(f"{MAIN_PUSH} && {FULL_RUN}", fetch.get("if"))
    checks.equal(True, fetch.get("continue-on-error"))
    checks.contains(fetch["env"].get("REPORTER_SHA", ""), "vars.TIMING_REPORT_SHA")
    start = step(core, "Stamp job start")
    checks.equal("timing_start", start.get("id"))
    checks.equal(
        f"steps.timing_fetch.outcome == 'success' && {FULL_RUN}", start.get("if")
    )
    report = step(core, "Write test timings even if tests failed")
    checks.equal("timing_report", report.get("id"))
    checks.equal(
        f"always() && steps.timing_start.outcome == 'success' && {FULL_RUN}",
        report.get("if"),
    )
    # The receiver matches this name against the job's commit status context.
    checks.equal(
        "${{ github.workflow }} / Test (core) (${{ github.event_name }})",
        report["env"].get("JOB_CONTEXT"),
    )
    for fragment in ('--artifact-dir "$RESULTS_DIRECTORY"', "--trx-glob 'tests.trx'"):
        checks.contains(command(report), fragment)
    upload = step(core, "Upload test timings")
    checks.equal(
        f"always() && steps.timing_report.outcome == 'success' && {FULL_RUN}",
        upload.get("if"),
    )
    checks.equal(UPLOAD_ACTION, upload.get("uses"))
    checks.equal(
        "ci-timings-core-${{ steps.host.outputs.slug }}", upload["with"]["name"]
    )


# The cheap gate jobs that either operating system takes.
LIGHT_JOBS = ("docs", "report-guard", "coverage-floor")
# Portable too, but they run only on main, so no Windows run can prove them before a merge.
LINUX_HELD_JOBS = ("publish-report", "nightly-alert")


def check_portable_jobs(checks, jobs):
    """Every step runs in Bash, and Python is the one the host step found, never a system's spelling."""
    labelled = [(name, "platform-agnostic-light") for name in LIGHT_JOBS]
    labelled += [(name, "ubuntu-latest") for name in LINUX_HELD_JOBS]
    for job_name, runner_label in labelled:
        job = jobs[job_name]
        checks.equal(runner_label, job.get("runs-on"), f"{job_name} runner label")
        uses_python = False
        for item in job["steps"]:
            if "run" not in item:
                continue
            label = f"{job_name} step '{item.get('name')}'"
            checks.equal("bash", item.get("shell"), f"{label} shell")
            for tool in ("pwsh", "python3 ", "python -", "jq "):
                checks.absent(item["run"], tool, label)
            uses_python = uses_python or "$PYTHON_COMMAND" in item["run"]
        if uses_python:
            checks.equal(
                'bash scripts/run-tests-core.sh --host-environment >> "$GITHUB_ENV"',
                command(step(job, "Select the host Python")),
                f"{job_name} host Python",
            )


def check_core(checks, jobs):
    for identifier, name in DISPLAY_NAMES.items():
        checks.equal(name, jobs[identifier].get("name"), f"{identifier} display name")
    core = jobs["core"]
    check_neutrality(checks, core)
    check_caches(checks, jobs)
    check_test_run(checks, core)
    check_advisory_coverage(checks, jobs)
    check_timings(checks, core)
    check_portable_jobs(checks, jobs)
