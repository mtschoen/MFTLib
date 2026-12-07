#!/usr/bin/env bash
# Offline tests for scripts/nightly-alert-issue.sh: a fake nightly_alert_api replaces the forge.
set -uo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
checks=0
failures=0
assert_equal() {
    checks=$((checks + 1))
    if [[ "$1" != "$2" ]]; then
        failures=$((failures + 1))
        printf 'FAIL: %s: expected [%s], got [%s]\n' "$3" "$1" "$2" >&2
    fi
}
calls="$(mktemp)"
trap 'rm -f "$calls"' EXIT

# One scenario in a subshell: $1 is the JSON array of open issues on page 1, $2 the RESULTS words (or the DECREASES
# text), $3 the entry function (nightly_alert_main by default). Prints the script's outcome line, then the recorded
# calls (method, path and any body).
run_scenario() {
    : > "$calls"
    (
        # shellcheck source=scripts/nightly-alert-issue.sh
        source "$root/scripts/nightly-alert-issue.sh"
        nightly_alert_api() {
            local body=''
            if [[ "$1" != GET ]]; then body=" $(jq -c . < /dev/stdin)"; fi
            printf '%s %s%s\n' "$1" "$2" "$body" >> "$calls"
            case "$1 $2" in
                'GET /issues?state=open&type=issues&limit=50&page=1') printf '%s' "$open_issues" ;;
                'POST /issues') printf '{"number": 77}' ;;
                *) printf '{}' ;;
            esac
        }
        open_issues="$1" RESULTS="$2" DECREASES="$2" RUN_URL='https://forge.example/run/9' DATE='2026-12-08' \
            "${3:-nightly_alert_main}"
    )
    cat "$calls"
}

marker='[{"number": 12, "title": "Nightly test run failed"}]'
near='[{"number": 13, "title": "Nightly test run failed again"}]'

output="$(run_scenario '[]' 'windows-coverage=success linux-coverage=failure docs=success publish-report=skipped')"
assert_equal 'created 77' "$(sed -n 1p <<< "$output")" 'a failure with no open issue files one'
assert_equal 'POST /issues' "$(sed -n 3p <<< "$output" | cut -d' ' -f1-2)" 'the issue is created'
assert_equal 'Nightly test run failed' "$(sed -n 3p <<< "$output" | cut -d' ' -f3- | jq -r .title)" 'fixed title'
body="$(sed -n 3p <<< "$output" | cut -d' ' -f3- | jq -r .body)"
assert_equal true "$([[ "$body" == *'- 2026-12-08: failed jobs: linux-coverage'*'- Run: https://forge.example/run/9'* ]] && echo true)" 'evidence names the failed job and the run'
assert_equal true "$([[ "$body" == '## Mechanism'* ]] && echo true)" 'body starts with the mechanism'

output="$(run_scenario "$marker" 'windows-coverage=cancelled linux-coverage=failure')"
assert_equal 'commented 12' "$(sed -n 1p <<< "$output")" 'a failure with the issue open comments on it'
assert_equal 'POST /issues/12/comments' "$(sed -n 3p <<< "$output" | cut -d' ' -f1-2)" 'comment target'
assert_equal true "$(sed -n 3p <<< "$output" | cut -d' ' -f3- | jq -r .body | grep -qF 'failed jobs: windows-coverage linux-coverage' && echo true)" 'cancelled counts as failed'
assert_equal 3 "$(wc -l <<< "$output" | tr -d ' ')" 'no second issue is opened'

output="$(run_scenario "$near" 'linux-coverage=failure')"
assert_equal 'created 77' "$(sed -n 1p <<< "$output")" 'a near-miss title is not the marker'

output="$(run_scenario "$marker" 'windows-coverage=success linux-coverage=success publish-report=skipped')"
assert_equal 'closed 12' "$(sed -n 1p <<< "$output")" 'a green nightly closes the open issue'
assert_equal 'POST /issues/12/comments' "$(sed -n 3p <<< "$output" | cut -d' ' -f1-2)" 'green comment target'
assert_equal 'PATCH /issues/12 {"state":"closed"}' "$(sed -n 4p <<< "$output")" 'the issue is closed'

output="$(run_scenario '[]' 'windows-coverage=success')"
assert_equal 'none' "$(sed -n 1p <<< "$output")" 'a green nightly with no open issue does nothing'
assert_equal 2 "$(wc -l <<< "$output" | tr -d ' ')" 'only the lookup is called'

output="$(run_scenario '[]' 'windows-coverage=bogus' 2>&1)"
assert_equal true "$([[ "$output" == *'Unexpected job result: windows-coverage=bogus'* ]] && echo true)" 'an unknown result fails'
assert_equal 0 "$(grep -c '^POST' <<< "$output")" 'an unknown result writes nothing'

decreased_marker='[{"number": 14, "title": "Nightly coverage decreased"}]'
decreases='Linux managed line: 92.01% -> 91.00% (-1.01)'

output="$(run_scenario '[]' "$decreases" nightly_alert_decrease)"
assert_equal 'created 77' "$(sed -n 1p <<< "$output")" 'a decrease with no open issue files one'
assert_equal 'Nightly coverage decreased' "$(sed -n 3p <<< "$output" | cut -d' ' -f3- | jq -r .title)" 'decrease title'
body="$(sed -n 3p <<< "$output" | cut -d' ' -f3- | jq -r .body)"
assert_equal true "$([[ "$body" == *'  - Linux managed line: 92.01% -> 91.00% (-1.01)'*'- Run: https://forge.example/run/9'* ]] && echo true)" 'decrease evidence names the measure and the run'

output="$(run_scenario "$decreased_marker" "$decreases" nightly_alert_decrease)"
assert_equal 'commented 14' "$(sed -n 1p <<< "$output")" 'a decrease with the issue open comments on it'
assert_equal 3 "$(wc -l <<< "$output" | tr -d ' ')" 'no second decrease issue is opened'

output="$(run_scenario "$marker" "$decreases" nightly_alert_decrease)"
assert_equal 'created 77' "$(sed -n 1p <<< "$output")" 'the failure issue is not the decrease marker'

output="$(run_scenario "$decreased_marker" '' nightly_alert_decrease)"
assert_equal 'none' "$(sed -n 1p <<< "$output")" 'no decrease writes nothing and never closes the issue'
assert_equal 1 "$(wc -l <<< "$output" | tr -d ' ')" 'no forge call without a decrease'

: > "$calls"
status=0
(
    # shellcheck source=scripts/nightly-alert-issue.sh
    source "$root/scripts/nightly-alert-issue.sh"
    nightly_alert_api() {
        printf '%s %s\n' "$1" "$2" >> "$calls"
        return 22
    }
    RESULTS='linux-coverage=failure' RUN_URL='https://forge.example/run/9' DATE='2026-12-08' nightly_alert_main
) > /dev/null 2>&1 || status=$?
assert_equal 22 "$status" 'a failed GET propagates its exit status'
assert_equal 0 "$(grep -cE '^(POST|PATCH) ' "$calls")" 'a failed GET writes nothing'

: > "$calls"
status=0
(
    # shellcheck source=scripts/nightly-alert-issue.sh
    source "$root/scripts/nightly-alert-issue.sh"
    nightly_alert_api() {
        printf '%s %s
' "$1" "$2" >> "$calls"
        return 22
    }
    DECREASES='Linux managed line: 92.01% -> 91.00% (-1.01)' RUN_URL='https://forge.example/run/9' DATE='2026-12-08' nightly_alert_decrease
) > /dev/null 2>&1 || status=$?
assert_equal 22 "$status" 'a failed GET propagates its exit status for a decrease'
assert_equal 0 "$(grep -cE '^(POST|PATCH) ' "$calls")" 'a failed GET writes no decrease issue'

assert_equal 0 "$(grep -c "$(printf '\342\200\224')" "$root/scripts/nightly-alert-issue.sh")" 'no em dash in the script'

printf 'nightly-alert-issue.tests.sh: %s checks, %s failures\n' "$checks" "$failures"
[[ "$failures" -eq 0 ]]
