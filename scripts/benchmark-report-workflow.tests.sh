#!/usr/bin/env bash
# Offline assertions on the benchmark report workflow and the CI that must ignore its commits, with negative controls.
set -uo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
workflow="$root/.gitea/workflows/benchmark-report.yml"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT

failures=0
checks=0
expect() {
    checks=$((checks + 1))
    if ! "${@:2}" > /dev/null 2>&1; then
        printf 'FAIL: %s\n' "$1" >&2
        failures=$((failures + 1))
    fi
}

# Prints one line per violated rule of the workflow at $1 (empty when it conforms).
workflow_violations() {
    local file="$1" top
    # Top-level trigger keys sit two spaces below "on:".
    top="$(awk '/^on:/ { inside = 1; next } /^[a-z]/ { inside = 0 } inside && /^  [a-z_]+:/ { print $1 }' "$file")"
    grep -qx 'schedule:' <<< "$top" || echo 'no schedule trigger'
    grep -qx 'workflow_dispatch:' <<< "$top" || echo 'no manual trigger'
    if grep -Eqx 'push:|pull_request:' <<< "$top"; then echo 'a push or pull request trigger could loop on the bot commit'; fi
    grep -Eq '^    - cron: ' "$file" || echo 'no cron entry'
    grep -qx '    runs-on: benchmark-quiet-host' "$file" || echo 'runs-on does not name the benchmark host label'
    grep -q "github.ref == 'refs/heads/main'" "$file" || echo 'the job is not limited to main'
    grep -qx "    if: github.ref == 'refs/heads/main' && vars.WINDOWS_CI != 'off' && (github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')" "$file" || echo 'the refresh job does not honour WINDOWS_CI and NIGHTLY_CI while preserving workflow_dispatch'
    grep -Fq "token: \${{ secrets.CI_REPORT_TOKEN }}" "$file" || echo 'checkout does not use the report bot token'
    grep -Fq "GITEA_TOKEN: \${{ secrets.CI_REPORT_TOKEN }}" "$file" || echo 'issue and push token missing'
    grep -Fq "SERVER_URL: \${{ github.server_url }}" "$file" || echo 'server url is not taken from the workflow'
    grep -Fq "REPOSITORY: \${{ github.repository }}" "$file" || echo 'repository is not taken from the workflow'
    grep -q "steps.decide.outputs.run == 'true'" "$file" || echo 'later steps are not gated on the decision'
    grep -q "Action = 'Decide'" "$file" || echo 'no decide step'
    grep -q 'cancel-in-progress: false' "$file" || echo 'a running capture may be cancelled'
}

violations="$(workflow_violations "$workflow")"
expect 'the workflow conforms' test -z "$violations"
[[ -z "$violations" ]] || printf '%s\n' "$violations" >&2

mutated_violations() {
    sed "$1" "$workflow" > "$scratch/mutated.yml"
    workflow_violations "$scratch/mutated.yml"
}
expect 'negative control: a push trigger is rejected' test -n "$(mutated_violations 's/^  workflow_dispatch:/  push:\n  workflow_dispatch:/')"
expect 'negative control: a generic runner label is rejected' test -n "$(mutated_violations 's/benchmark-quiet-host/windows-latest/')"
expect 'negative control: a missing schedule is rejected' test -n "$(mutated_violations 's/^  schedule:/  scheduled:/')"
expect 'negative control: a hard-coded server is rejected' test -n "$(mutated_violations 's/SERVER_URL: .*/SERVER_URL: x/')"
expect 'negative control: removing NIGHTLY_CI opt-out is rejected' test -n "$(mutated_violations "s/ && (github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')//")"
expect 'negative control: disabling workflow_dispatch when NIGHTLY_CI is off is rejected' test -n "$(mutated_violations "s/(github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')/vars.NIGHTLY_CI != 'off'/")"

# The script the workflow calls guards against the bot's own commits and has a default bot identity.
expect 'the refresh script skips bot-only commits' grep -q 'only report bot commits follow the measured revision' "$root/scripts/benchmark-report-refresh.ps1"
expect 'the refresh script names the same bot as publish-report' grep -q "BotName = 'test-report-bot'" "$root/scripts/benchmark-report-refresh.ps1"
publish_report_job() { awk '/^  publish-report:$/ { selected = 1; next } /^  [a-z][a-z-]*:$/ { selected = 0 } selected' "$root/.gitea/workflows/test.yml"; }
expect 'publish-report runs on the nightly or a dispatch' \
    test "$(publish_report_job | grep -c -e "github.event_name == 'schedule'" -e "github.event_name == 'workflow_dispatch'")" -ge 1
expect 'publish-report never runs for a push, so the bot commit publishes nothing' \
    test "$(publish_report_job | grep -c "github.event_name == 'push'")" -eq 0
expect 'notify before pushing a new nightly baseline' \
    test "$(publish_report_job | grep -F -e 'bash scripts/nightly-alert-issue.sh decrease' -e 'git push origin HEAD:main')" = \
    $'          bash scripts/nightly-alert-issue.sh decrease\n          git push origin HEAD:main'

test_nightly_report_order() (
    set -eu
    local fixture="$scratch/nightly" measured
    mkdir -p "$fixture/tools" "$fixture/artifacts/test-report-linux/managed" "$fixture/bin"
    cd "$fixture"
    cp "$root"/tools/{generate_test_report,coverage_decrease}.py tools/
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
    python3 -B tools/generate_test_report.py --windows-skipped --linux-artifact "$linux" \
        --commit "$measured" --run-id 20 --generated-at 2026-12-07T12:00:00Z --output-path TEST-REPORT.md
    git add TEST-REPORT.md
    git commit -qm 'Publish newer nightly'
    git commit -qm 'Advance main in code only' --allow-empty

    publish_report_job | awk '
        /^        id: summary$/ { summary = 1 }
        summary && /^        run: \|$/ { body = 1; next }
        body && /^          / { print substr($0, 11); next }
        body { body = summary = 0 }
    ' > "$fixture/summary.sh"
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
    grep -qx 'publish=true' "$GITHUB_OUTPUT"
    grep -qx 'Workflow run: 30' TEST-REPORT.md
    grep -Fxq 'Linux managed line: 95.00% -> 94.00% (-1.00)' "$RUNNER_TEMP/coverage-decreases.txt"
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
expect 'aislop ignores baseline-only pushes' grep -q "paths-ignore: \['TEST-REPORT.md', 'Benchmark/baselines/\*\*'\]" "$root/.gitea/workflows/aislop.yml"
expect 'sync-consumers ignores baseline-only pushes' grep -q "'Benchmark/baselines/\*\*'" "$root/.gitea/workflows/sync-consumers.yml"
expect 'test.yml has no path filters that could leave required checks pending' test "$(grep -E -c '^[[:space:]]+paths(-ignore)?:' "$root/.gitea/workflows/test.yml")" -eq 0

if ((failures > 0)); then
    printf '%d of %d checks failed\n' "$failures" "$checks" >&2
    exit 1
fi
printf 'benchmark report workflow tests passed: %d checks\n' "$checks"
