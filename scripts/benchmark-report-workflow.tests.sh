#!/usr/bin/env bash
# Offline assertions on the benchmark report workflow and the CI that must ignore its commits, with negative controls.
# Files are read once into shell variables and matched with bash patterns; structural checks parse the workflows with PyYAML.
set -uo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
workflow="$root/.gitea/workflows/benchmark-report.yml"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
nl=$'\n'

failures=0
checks=0
expect() {
    checks=$((checks + 1))
    if ! "${@:2}" > /dev/null 2>&1; then
        printf 'FAIL: %s\n' "$1" >&2
        failures=$((failures + 1))
    fi
}

# Reads file $2 into variable $1 without a subshell.
slurp() { IFS= read -r -d '' "$1" < "$2" || :; }

# Prints one line per violated rule of the benchmark workflow at $1.
workflow_violations() {
    python3 - "$1" <<'PY'
import sys
import yaml

with open(sys.argv[1], encoding="utf-8") as stream:
    document = yaml.safe_load(stream)
errors = []
triggers = document.get("on", document.get(True, {}))
if "schedule" not in triggers:
    errors.append("no schedule trigger")
if "workflow_dispatch" not in triggers:
    errors.append("no manual trigger")
if "push" in triggers or "pull_request" in triggers:
    errors.append("a push or pull request trigger could loop on the bot commit")
if not triggers.get("schedule") or "cron" not in triggers["schedule"][0]:
    errors.append("no cron entry")
job = document["jobs"]["refresh"]
if job.get("runs-on") != "benchmark-quiet-host":
    errors.append("runs-on does not name the benchmark host label")
condition = " ".join(str(job.get("if", "")).split())
expected = "github.ref == 'refs/heads/main' && vars.WINDOWS_CI != 'off' && (github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')"
if condition != expected:
    errors.append("the refresh job does not honour WINDOWS_CI and NIGHTLY_CI while preserving workflow_dispatch")
steps = job["steps"]
checkout = next(step for step in steps if step.get("uses") == "actions/checkout@v4")
if checkout.get("with", {}).get("token") != "${{ secrets.CI_REPORT_TOKEN }}":
    errors.append("checkout does not use the report bot token")
publish = steps[-1]
environment = publish.get("env", {})
for name, value in (("GITEA_TOKEN", "${{ secrets.CI_REPORT_TOKEN }}"), ("SERVER_URL", "${{ github.server_url }}"), ("REPOSITORY", "${{ github.repository }}")):
    if environment.get(name) != value:
        errors.append(f"{name} is not taken from the workflow")
if any(step.get("if") != "steps.decide.outputs.run == 'true'" for step in steps[2:]):
    errors.append("later steps are not gated on the decision")
if "Action = 'Decide'" not in steps[1].get("run", ""):
    errors.append("no decide step")
if document.get("concurrency", {}).get("cancel-in-progress") is not False:
    errors.append("a running capture may be cancelled")
print("\n".join(errors))
PY
}

violation_text="$(workflow_violations "$workflow")" || violation_text='the workflow could not be parsed'
expect 'the workflow conforms' test -z "$violation_text"
[[ -z "$violation_text" ]] || printf '%s\n' "$violation_text" >&2

# Applies the sed expression $2 to the workflow and expects at least one violation.
expect_rejected() {
    sed "$2" "$workflow" > "$scratch/mutated.yml"
    violation_text="$(workflow_violations "$scratch/mutated.yml")"
    expect "$1" test -n "$violation_text"
}
expect_rejected 'negative control: a push trigger is rejected' 's/^  workflow_dispatch:/  push:\n  workflow_dispatch:/'
expect_rejected 'negative control: a generic runner label is rejected' 's/benchmark-quiet-host/windows-latest/'
expect_rejected 'negative control: a missing schedule is rejected' 's/^  schedule:/  scheduled:/'
expect_rejected 'negative control: a hard-coded server is rejected' 's/SERVER_URL: .*/SERVER_URL: x/'
expect_rejected 'negative control: removing NIGHTLY_CI opt-out is rejected' "s/ && (github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')//"
expect_rejected 'negative control: disabling workflow_dispatch when NIGHTLY_CI is off is rejected' "s/(github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')/vars.NIGHTLY_CI != 'off'/"

# Prints one line per violated publish-report invariant in test.yml.
publish_report_violations() {
    python3 - "$1" <<'PY'
import sys
import yaml

with open(sys.argv[1], encoding="utf-8") as stream:
    document = yaml.safe_load(stream)
job = document["jobs"]["publish-report"]
errors = []
condition = " ".join(str(job.get("if", "")).split())
expected = "always() && !cancelled() && needs.linux-coverage.result == 'success' && (needs.windows-coverage.result == 'success' || needs.windows-coverage.result == 'skipped') && github.ref == 'refs/heads/main' && ((github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch')"
if condition != expected:
    errors.append("publish-report must run only for an enabled nightly or a dispatch on main")
steps = job["steps"]
summary = next(step for step in steps if step.get("id") == "summary")
if summary.get("run") != "bash scripts/publish-test-report-summary.sh":
    errors.append("the summary step does not invoke its standalone script")
notify = next(index for index, step in enumerate(steps) if step.get("name") == "Report a coverage decrease against the previous nightly")
commit = next(index for index, step in enumerate(steps) if step.get("name") == "Commit the generated report as test-report-bot")
if notify >= commit:
    errors.append("coverage notification must precede publication")
print("\n".join(errors))
PY
}
violation_text="$(publish_report_violations "$root/.gitea/workflows/test.yml")" || violation_text='test.yml could not be parsed'
expect 'publish-report runs on the nightly or a dispatch, never on push, and notifies before publishing' test -z "$violation_text"
[[ -z "$violation_text" ]] || printf '%s\n' "$violation_text" >&2
sed "s/github.event_name == 'workflow_dispatch')/github.event_name == 'workflow_dispatch' || github.event_name == 'push')/" \
    "$root/.gitea/workflows/test.yml" > "$scratch/publish-push.yml"
violation_text="$(publish_report_violations "$scratch/publish-push.yml")"
expect 'negative control: a publish-report push rule is rejected' test -n "$violation_text"

test_nightly_report_order() (
    set -eu
    local fixture="$scratch/nightly" measured output_text
    mkdir -p "$fixture/tools" "$fixture/artifacts/test-report-linux/managed" "$fixture/bin"
    cd "$fixture"
    cp "$root"/tools/{generate_test_report,coverage_decrease,combine_coverage,native_line_coverage}.py tools/
    cp "$root"/tools/nightly-coverage-floors.json tools/
    git init -q -b main
    git config user.name 'Report fixture'
    git config user.email 'report@example.invalid'
    git remote add origin .
    git add tools
    git commit -qm 'Measured code'
    measured=$(git rev-parse HEAD)

    local linux="$fixture/artifacts/test-report-linux"
    printf '%s\n' "$measured" > "$linux/commit.txt"
    printf '%s\n' '<TestRun><ResultSummary><Counters total="1" passed="1" failed="0"/></ResultSummary>' \
        '<Results><UnitTestResult outcome="Passed"/></Results>' \
        '<TestDefinitions><UnitTest storage="mftlib.tests.dll"/></TestDefinitions></TestRun>' > "$linux/managed.trx"
    printf '<coverage line-rate="0.95" branch-rate="0.95"/>\n' > "$linux/managed/coverage.cobertura.xml"
    printf 'lines: 95.0%% (950 out of 1000)\n' > "$linux/summary.txt"
    python3 -B tools/generate_test_report.py --windows-skipped --linux-artifact "$linux" \
        --commit "$measured" --run-id 20 --generated-at 2026-12-07T12:00:00Z --output-path TEST-REPORT.md
    git add TEST-REPORT.md
    git commit -qm 'Publish newer nightly'
    git commit -qm 'Advance main in code only' --allow-empty

    export RUNNER_TEMP="$fixture/artifacts" GITHUB_OUTPUT="$fixture/outputs"
    export SOURCE_COMMIT="$measured" WINDOWS_RESULT=skipped
    export SERVER_URL=https://forge.invalid REPOSITORY=fixture/repo GITEA_TOKEN=fixture
    cat > "$fixture/bin/curl" <<'CURL'
#!/usr/bin/env bash
printf '{"head_sha":"%s","created_at":"%s"}\n' "$SOURCE_COMMIT" "$CREATED_AT"
CURL
    chmod +x "$fixture/bin/curl"
    export PATH="$fixture/bin:$PATH"
    printf '<coverage line-rate="0.94" branch-rate="0.95"/>\n' > "$linux/managed/coverage.cobertura.xml"
    printf 'lines: 94.0%% (940 out of 1000)\n' > "$linux/summary.txt"

    export WORKFLOW_RUN=10
    export CREATED_AT=2026-12-07T12:30:00+01:00
    git checkout -q --detach "$measured"
    : > "$GITHUB_OUTPUT"
    bash "$root/scripts/publish-test-report-summary.sh"
    if [[ -s "$GITHUB_OUTPUT" || -s "$RUNNER_TEMP/coverage-decreases.txt" ]] ||
        ! git diff --quiet main -- TEST-REPORT.md; then
        echo 'An older rerun must not replace the baseline or report a decrease.' >&2
        exit 1
    fi

    local forged_commit
    git checkout -q --detach "$measured"
    : > "$GITHUB_OUTPUT"
    for forged_commit in '' 0000000000000000000000000000000000000000; do
        if SOURCE_COMMIT="$forged_commit" bash "$root/scripts/publish-test-report-summary.sh" 2> /dev/null; then
            echo 'A missing or different run commit must fail the summary.' >&2
            exit 1
        fi
    done
    [[ ! -s "$GITHUB_OUTPUT" ]]

    export WORKFLOW_RUN=30
    CREATED_AT=2026-12-07T12:30:00Z
    git checkout -q --detach "$measured"
    bash "$root/scripts/publish-test-report-summary.sh"
    test "$(git rev-parse HEAD)" = "$(git rev-parse main)"
    slurp output_text "$GITHUB_OUTPUT"
    [[ "$nl$output_text" == *"${nl}publish=true$nl"* ]]
    slurp output_text TEST-REPORT.md
    [[ "$nl$output_text" == *"${nl}Workflow run: 30$nl"* ]]
    slurp output_text "$RUNNER_TEMP/coverage-decreases.txt"
    output_text="${output_text//$'\r'$'\n'/$nl}"
    [[ "$nl$output_text$nl" == *"${nl}Linux native line: 95% -> 94% (-1)$nl"* ]]
)
checks=$((checks + 1))
test_nightly_report_order
report_order_status=$?
if ((report_order_status != 0)); then
    failures=$((failures + 1))
fi

for script in benchmark-report-refresh.ps1 benchmark-quiet-gate.ps1 benchmark-report-capture.ps1 benchmark-report-issue.ps1; do
    expect "the workflow's scripts exist: $script" test -f "$root/scripts/$script"
done

# Other CI ignores the report commits as it ignores TEST-REPORT.md.
aislop_workflow=''
sync_workflow=''
slurp aislop_workflow "$root/.gitea/workflows/aislop.yml"
slurp sync_workflow "$root/.gitea/workflows/sync-consumers.yml"
expect 'aislop ignores baseline-only pushes' test "${aislop_workflow#*"paths-ignore: ['TEST-REPORT.md', 'Benchmark/baselines/**']"}" != "$aislop_workflow"
expect 'sync-consumers admits no baseline path' test "${sync_workflow#*"Benchmark/baselines"}" = "$sync_workflow"
path_filters=0
while IFS= read -r line; do
    if [[ "$line" =~ ^[[:space:]]+paths(-ignore)?: ]]; then path_filters=$((path_filters + 1)); fi
done < "$root/.gitea/workflows/test.yml"
expect 'test.yml has no path filters that could leave required checks pending' test "$path_filters" -eq 0

if ((failures > 0)); then
    printf '%d of %d checks failed\n' "$failures" "$checks" >&2
    exit 1
fi
printf 'benchmark report workflow tests passed: %d checks\n' "$checks"
