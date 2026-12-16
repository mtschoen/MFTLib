#!/usr/bin/env bash
# Offline assertions on the benchmark report workflow and the CI that must ignore its commits, with negative controls.
# Files are read once into shell variables and matched with bash patterns, so a check launches no grep or subshell.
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

# Counts the lines of $1 that contain any later argument (fixed text) into match_count, and collects them in matched.
match_count=0
matched=''
count_containing() {
    local line pattern
    match_count=0
    matched=''
    while IFS= read -r line; do
        for pattern in "${@:2}"; do
            if [[ "$line" == *"$pattern"* ]]; then
                match_count=$((match_count + 1))
                matched+="$line$nl"
                break
            fi
        done
    done <<< "$1"
}

workflow_text=''
violation_text=''
violate_unless_line() { [[ "$workflow_text" == *"$nl$1$nl"* ]] || violation_text+="$2$nl"; }
violate_unless_text() { [[ "$workflow_text" == *"$1"* ]] || violation_text+="$2$nl"; }

# Sets violation_text to one line per violated rule of the workflow at $1 (empty when it conforms).
workflow_violations() {
    local line first top="$nl" inside=false
    violation_text=''
    slurp workflow_text "$1"
    workflow_text="$nl$workflow_text$nl"
    # Top-level trigger keys sit two spaces below "on:".
    while IFS= read -r line; do
        if [[ "$line" == on:* ]]; then
            inside=true
            continue
        fi
        if [[ "$line" =~ ^[a-z] ]]; then inside=false; fi
        if [[ "$inside" == true && "$line" =~ ^\ \ [a-z_]+: ]]; then
            read -r first _ <<< "$line"
            top+="$first$nl"
        fi
    done <<< "$workflow_text"
    [[ "$top" == *"${nl}schedule:$nl"* ]] || violation_text+="no schedule trigger$nl"
    [[ "$top" == *"${nl}workflow_dispatch:$nl"* ]] || violation_text+="no manual trigger$nl"
    if [[ "$top" == *"${nl}push:$nl"* || "$top" == *"${nl}pull_request:$nl"* ]]; then
        violation_text+="a push or pull request trigger could loop on the bot commit$nl"
    fi
    violate_unless_text "$nl    - cron: " 'no cron entry'
    violate_unless_line '    runs-on: benchmark-quiet-host' 'runs-on does not name the benchmark host label'
    violate_unless_text "github.ref == 'refs/heads/main'" 'the job is not limited to main'
    violate_unless_line "    if: github.ref == 'refs/heads/main' && vars.WINDOWS_CI != 'off' && (github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')" 'the refresh job does not honour WINDOWS_CI and NIGHTLY_CI while preserving workflow_dispatch'
    violate_unless_text "token: \${{ secrets.CI_REPORT_TOKEN }}" 'checkout does not use the report bot token'
    violate_unless_text "GITEA_TOKEN: \${{ secrets.CI_REPORT_TOKEN }}" 'issue and push token missing'
    violate_unless_text "SERVER_URL: \${{ github.server_url }}" 'server url is not taken from the workflow'
    violate_unless_text "REPOSITORY: \${{ github.repository }}" 'repository is not taken from the workflow'
    violate_unless_text "steps.decide.outputs.run == 'true'" 'later steps are not gated on the decision'
    violate_unless_text "Action = 'Decide'" 'no decide step'
    violate_unless_text 'cancel-in-progress: false' 'a running capture may be cancelled'
}

workflow_violations "$workflow"
expect 'the workflow conforms' test -z "$violation_text"
[[ -z "$violation_text" ]] || printf '%s' "$violation_text" >&2

# Applies the sed expression $2 to the workflow and expects at least one violation.
expect_rejected() {
    sed "$2" "$workflow" > "$scratch/mutated.yml"
    workflow_violations "$scratch/mutated.yml"
    expect "$1" test -n "$violation_text"
}
expect_rejected 'negative control: a push trigger is rejected' 's/^  workflow_dispatch:/  push:\n  workflow_dispatch:/'
expect_rejected 'negative control: a generic runner label is rejected' 's/benchmark-quiet-host/windows-latest/'
expect_rejected 'negative control: a missing schedule is rejected' 's/^  schedule:/  scheduled:/'
expect_rejected 'negative control: a hard-coded server is rejected' 's/SERVER_URL: .*/SERVER_URL: x/'
expect_rejected 'negative control: removing NIGHTLY_CI opt-out is rejected' "s/ && (github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')//"
expect_rejected 'negative control: disabling workflow_dispatch when NIGHTLY_CI is off is rejected' "s/(github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')/vars.NIGHTLY_CI != 'off'/"

# The script the workflow calls guards against the bot's own commits and has a default bot identity.
refresh_script=''
slurp refresh_script "$root/scripts/benchmark-report-refresh.ps1"
expect 'the refresh script skips bot-only commits' test "${refresh_script#*only report bot commits follow the measured revision}" != "$refresh_script"
expect 'the refresh script names the same bot as publish-report' test "${refresh_script#*"BotName = 'test-report-bot'"}" != "$refresh_script"
publish_report_job() { awk '/^  publish-report:$/ { selected = 1; next } /^  [a-z][a-z-]*:$/ { selected = 0 } selected' "$root/.gitea/workflows/test.yml"; }
publish_job="$(publish_report_job)"
count_containing "$publish_job" "github.event_name == 'schedule'" "github.event_name == 'workflow_dispatch'"
expect 'publish-report runs on the nightly or a dispatch' test "$match_count" -ge 1
count_containing "$publish_job" "github.event_name == 'push'"
expect 'publish-report never runs for a push, so the bot commit publishes nothing' test "$match_count" -eq 0
count_containing "$publish_job" 'python3 -B tools/nightly_alert_issue.py decrease' 'git push origin HEAD:main'
expect 'notify before pushing a new nightly baseline' \
    test "${matched%"$nl"}" = $'          python3 -B tools/nightly_alert_issue.py decrease\n          git push origin HEAD:main'

test_nightly_report_order() (
    set -eu
    local fixture="$scratch/nightly" measured line summary=false body=false output_text
    mkdir -p "$fixture/tools" "$fixture/artifacts/test-report-linux/managed" "$fixture/bin"
    cd "$fixture"
    cp "$root"/tools/{generate_test_report,coverage_decrease,combine_coverage}.py tools/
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

    while IFS= read -r line; do
        if [[ "$line" == '        id: summary' ]]; then summary=true; fi
        if [[ "$summary" == true && "$line" == '        run: |' ]]; then
            body=true
            continue
        fi
        if [[ "$body" == true ]]; then
            if [[ "$line" == '          '* ]]; then
                printf '%s\n' "${line:10}"
                continue
            fi
            body=false
            summary=false
        fi
    done <<< "$publish_job" > "$fixture/summary.sh"
    test -s "$fixture/summary.sh"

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
    bash "$fixture/summary.sh"
    if [[ -s "$GITHUB_OUTPUT" || -s "$RUNNER_TEMP/coverage-decreases.txt" ]] ||
        ! git diff --quiet main -- TEST-REPORT.md; then
        echo 'An older rerun must not replace the baseline or report a decrease.' >&2
        exit 1
    fi

    export WORKFLOW_RUN=30
    CREATED_AT=2026-12-07T12:30:00Z
    git checkout -q --detach "$measured"
    bash "$fixture/summary.sh"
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
