#!/usr/bin/env bash
# Offline tests for scripts/nightly-alert-issue.sh: a fake nightly_alert_api replaces the forge.
# Checks read the recorded lines through bash builtins (arrays, parameter expansion, pattern tests); only jq decodes the
# JSON bodies the script writes, so a check forks no sed, cut, wc, grep or command substitution.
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
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
calls="$scratch/calls"
outcome="$scratch/outcome"
: > "$calls"

# One scenario in a subshell: $1 is the JSON array of open issues on page 1, $2 the RESULTS words (or the DECREASES
# text), $3 the entry function (nightly_alert_main by default). Fills the array `lines` with the script's outcome line,
# then the recorded calls (method, path and any body). Standard error goes to fd $error_fd (2 by default; set to 1
# to capture stderr into the outcome file).
error_fd=2
lines=()
run_scenario() {
    : > "$calls"
    (
        # shellcheck source=scripts/nightly-alert-issue.sh
        source "$root/scripts/nightly-alert-issue.sh"
        open_issues=''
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
        open_issues="$1"; RESULTS="$2" DECREASES="$2" RUN_URL='https://forge.example/run/9' DATE='2026-12-08' \
            "${3:-nightly_alert_main}"
    ) > "$outcome" 2>&"$error_fd"
    mapfile -t lines < "$outcome"
    mapfile -t -O "${#lines[@]}" lines < "$calls"
}

# Splits the recorded line at index $1 into call_head ("METHOD /path") and call_json (the body, when present).
call_head=''
call_json=''
split_call() {
    local method path
    read -r method path call_json <<< "${lines[$1]:-}"
    call_head="$method $path"
}

# Sets title_text and body_text from the JSON body of the line at index $1 with one jq launch.
title_text=''
body_text=''
decode_call() {
    split_call "$1"
    { IFS= read -r -d '' title_text; IFS= read -r -d '' body_text; } < <(jq -j '.title // "", "\u0000", .body // "", "\u0000"' <<< "$call_json")
}

# Counts the lines that start with $1 into match_count.
match_count=0
count_starting() {
    local line
    match_count=0
    for line in "${lines[@]}"; do
        if [[ "$line" == "$1"* ]]; then match_count=$((match_count + 1)); fi
    done
}

# Counts the POST and PATCH lines in the calls file into match_count.
count_writes() {
    local line
    match_count=0
    while IFS= read -r line; do
        if [[ "$line" == 'POST '* || "$line" == 'PATCH '* ]]; then match_count=$((match_count + 1)); fi
    done < "$calls"
}

verdict=false
marker='[{"number": 12, "title": "Nightly test run failed"}]'
near='[{"number": 13, "title": "Nightly test run failed again"}]'

run_scenario '[]' 'windows-coverage=success linux-coverage=failure docs=success publish-report=skipped'
assert_equal 'created 77' "${lines[0]:-}" 'a failure with no open issue files one'
split_call 2
assert_equal 'POST /issues' "$call_head" 'the issue is created'
decode_call 2
assert_equal 'Nightly test run failed' "$title_text" 'fixed title'
verdict=false
[[ "$body_text" == *'- 2026-12-08: failed jobs: linux-coverage'*'- Run: https://forge.example/run/9'* ]] && verdict=true
assert_equal true "$verdict" 'evidence names the failed job and the run'
verdict=false
[[ "$body_text" == '## Mechanism'* ]] && verdict=true
assert_equal true "$verdict" 'body starts with the mechanism'

run_scenario "$marker" 'windows-coverage=cancelled linux-coverage=failure'
assert_equal 'commented 12' "${lines[0]:-}" 'a failure with the issue open comments on it'
split_call 2
assert_equal 'POST /issues/12/comments' "$call_head" 'comment target'
decode_call 2
verdict=false
[[ "$body_text" == *'failed jobs: windows-coverage linux-coverage'* ]] && verdict=true
assert_equal true "$verdict" 'cancelled counts as failed'
assert_equal 3 "${#lines[@]}" 'no second issue is opened'

run_scenario "$near" 'linux-coverage=failure'
assert_equal 'created 77' "${lines[0]:-}" 'a near-miss title is not the marker'

run_scenario "$marker" 'windows-coverage=success linux-coverage=success publish-report=skipped'
assert_equal 'closed 12' "${lines[0]:-}" 'a green nightly closes the open issue'
split_call 2
assert_equal 'POST /issues/12/comments' "$call_head" 'green comment target'
assert_equal 'PATCH /issues/12 {"state":"closed"}' "${lines[3]:-}" 'the issue is closed'

run_scenario '[]' 'windows-coverage=success'
assert_equal 'none' "${lines[0]:-}" 'a green nightly with no open issue does nothing'
assert_equal 2 "${#lines[@]}" 'only the lookup is called'

error_fd=1
run_scenario '[]' 'windows-coverage=bogus'
error_fd=2
verdict=false
[[ "${lines[*]}" == *'Unexpected job result: windows-coverage=bogus'* ]] && verdict=true
assert_equal true "$verdict" 'an unknown result fails'
count_starting POST
assert_equal 0 "$match_count" 'an unknown result writes nothing'

decreased_marker='[{"number": 14, "title": "Nightly coverage decreased"}]'
decreases='Linux managed line: 92.01% -> 91.00% (-1.01)'

run_scenario '[]' "$decreases" nightly_alert_decrease
assert_equal 'created 77' "${lines[0]:-}" 'a decrease with no open issue files one'
decode_call 2
assert_equal 'Nightly coverage decreased' "$title_text" 'decrease title'
verdict=false
[[ "$body_text" == *'  - Linux managed line: 92.01% -> 91.00% (-1.01)'*'- Run: https://forge.example/run/9'* ]] && verdict=true
assert_equal true "$verdict" 'decrease evidence names the measure and the run'

run_scenario "$decreased_marker" "$decreases" nightly_alert_decrease
assert_equal 'commented 14' "${lines[0]:-}" 'a decrease with the issue open comments on it'
assert_equal 3 "${#lines[@]}" 'no second decrease issue is opened'

run_scenario "$marker" "$decreases" nightly_alert_decrease
assert_equal 'created 77' "${lines[0]:-}" 'the failure issue is not the decrease marker'

run_scenario "$decreased_marker" '' nightly_alert_decrease
assert_equal 'none' "${lines[0]:-}" 'no decrease writes nothing and never closes the issue'
assert_equal 1 "${#lines[@]}" 'no forge call without a decrease'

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
count_writes
assert_equal 0 "$match_count" 'a failed GET writes nothing'

: > "$calls"
status=0
(
    # shellcheck source=scripts/nightly-alert-issue.sh
    source "$root/scripts/nightly-alert-issue.sh"
    nightly_alert_api() {
        printf '%s %s\n' "$1" "$2" >> "$calls"
        return 22
    }
    DECREASES='Linux managed line: 92.01% -> 91.00% (-1.01)' RUN_URL='https://forge.example/run/9' DATE='2026-12-08' nightly_alert_decrease
) > /dev/null 2>&1 || status=$?
assert_equal 22 "$status" 'a failed GET propagates its exit status for a decrease'
count_writes
assert_equal 0 "$match_count" 'a failed GET writes no decrease issue'

script_text="$(< "$root/scripts/nightly-alert-issue.sh")"
verdict=false
[[ "$script_text" == *$'\342\200\224'* ]] && verdict=true
assert_equal false "$verdict" 'no em dash in the script'

printf 'nightly-alert-issue.tests.sh: %s checks, %s failures\n' "$checks" "$failures"
[[ "$failures" -eq 0 ]]
