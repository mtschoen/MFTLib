#!/usr/bin/env bash
# nightly-alert-issue.sh - keeps two fixed-title issues in step with the nightly test run (.gitea/workflows/test.yml).
#
# results (job nightly-alert, the default): a nightly with a failed or cancelled job files the issue "Nightly test run
# failed", or comments on it when it is already open; a nightly with none comments on an open one and closes it.
# decrease (job publish-report): when the nightly measured lower coverage than the previous nightly, files the issue
# "Nightly coverage decreased", or comments on it when it is already open. A decrease itself does not fail the run,
# but a delivery failure prevents report publication. The issue is closed by hand.
# An issue is found by its exact title among open issues (pull requests excluded), never by fuzzy search.
#
# Environment: RUN_URL, GITEA_TOKEN, SERVER_URL, REPOSITORY; DATE (optional, defaults to today in UTC); for results,
# RESULTS ("<job>=<result>" words, the needs results of the nightly jobs); for decrease, DECREASES (one decrease per
# line, as tools/coverage_decrease.py prints them).
# Every forge call goes through nightly_alert_api (method, path; a JSON body on standard input for writes), which the
# tests in scripts/nightly-alert-issue.tests.sh replace.
set -eu
set -o pipefail

nightly_alert_title='Nightly test run failed'
nightly_alert_decrease_title='Nightly coverage decreased'

nightly_alert_api() {
    local method="$1" path="$2"
    local -a arguments=(--fail --silent --show-error -X "$method" -H "Authorization: token $GITEA_TOKEN")
    if [[ "$method" != GET ]]; then arguments+=(-H 'Content-Type: application/json' --data-binary @-); fi
    curl "${arguments[@]}" "$SERVER_URL/api/v1/repos/$REPOSITORY$path"
}

# Prints the number of the open issue titled $1, or nothing.
nightly_alert_find_issue() {
    local title="$1" page response count number
    for ((page = 1; page <= 40; page++)); do
        response="$(nightly_alert_api GET "/issues?state=open&type=issues&limit=50&page=$page")" || return $?
        number="$(jq -r --arg title "$title" 'map(select(.title == $title)) | first | .number // empty' <<< "$response")" || return $?
        if [[ -n "$number" ]]; then
            printf '%s\n' "$number"
            return 0
        fi
        count="$(jq -r 'length' <<< "$response")" || return $?
        [[ "$count" -ge 50 ]] || return 0
    done
}

# Prints the failed or cancelled job names from RESULTS, space separated.
nightly_alert_failed_jobs() {
    local word words failed=()
    read -ra words <<< "$1"
    for word in "${words[@]}"; do
        case "${word#*=}" in
            failure|cancelled) failed+=("${word%%=*}") ;;
            success|skipped) ;;
            *) printf 'Unexpected job result: %s\n' "$word" >&2; return 1 ;;
        esac
    done
    printf '%s\n' "${failed[*]}"
}

nightly_alert_main() {
    local failed number date="${DATE:-$(date -u +%Y-%m-%d)}" evidence body
    failed="$(nightly_alert_failed_jobs "$RESULTS")" || return $?
    number="$(nightly_alert_find_issue "$nightly_alert_title")" || return $?
    evidence="- $date: failed jobs: ${failed:-none}"$'\n'"- Run: $RUN_URL"
    if [[ -z "$failed" ]]; then
        if [[ -n "$number" ]]; then
            jq -n --arg body "The nightly run passed."$'\n\n'"- $date"$'\n'"- Run: $RUN_URL" '{body: $body}' |
                nightly_alert_api POST "/issues/$number/comments" > /dev/null
            jq -n '{state: "closed"}' | nightly_alert_api PATCH "/issues/$number" > /dev/null
            printf 'closed %s\n' "$number"
        else
            printf 'none\n'
        fi
        return 0
    fi
    if [[ -n "$number" ]]; then
        jq -n --arg body "Failed again."$'\n\n'"$evidence" '{body: $body}' |
            nightly_alert_api POST "/issues/$number/comments" > /dev/null
        printf 'commented %s\n' "$number"
        return 0
    fi
    body="## Mechanism

The scheduled nightly run of the test workflow failed. The full-suite coverage gates (Windows and Linux, managed and native) and the tests that write MFT dump files run only there, so this failure is not seen on pull requests or main pushes.

## Evidence

$evidence

## Detection

The nightly-alert job of the test workflow files this issue, or comments on it, after each failed nightly.

## Done when

A nightly run passes. That run comments and closes this issue."
    number="$(jq -n --arg title "$nightly_alert_title" --arg body "$body" '{title: $title, body: $body}' |
        nightly_alert_api POST /issues | jq -r '.number')"
    printf 'created %s\n' "$number"
}

nightly_alert_decrease() {
    local number date="${DATE:-$(date -u +%Y-%m-%d)}" evidence body
    if [[ -z "${DECREASES//[[:space:]]/}" ]]; then
        printf 'none\n'
        return 0
    fi
    local bullet=$'\n  - '
    evidence="- $date, against the previous nightly:$bullet${DECREASES//$'\n'/$bullet}"$'\n'"- Run: $RUN_URL"
    number="$(nightly_alert_find_issue "$nightly_alert_decrease_title")" || return $?
    if [[ -n "$number" ]]; then
        jq -n --arg body "Coverage decreased again."$'\n\n'"$evidence" '{body: $body}' |
            nightly_alert_api POST "/issues/$number/comments" > /dev/null
        printf 'commented %s\n' "$number"
        return 0
    fi
    body="## Mechanism

The nightly run measured lower coverage than the previous nightly on main. A decrease is advisory; a drop of more than 10 points rejects the Windows measurement.

## Evidence

$evidence

## Detection

The publish-report job of the test workflow compares the report it publishes with the previous one (tools/coverage_decrease.py) and files this issue, or comments on it, on any decrease.

## Done when

The decrease is explained or the coverage is restored, and someone closes this issue by hand."
    number="$(jq -n --arg title "$nightly_alert_decrease_title" --arg body "$body" '{title: $title, body: $body}' |
        nightly_alert_api POST /issues | jq -r '.number')"
    printf 'created %s\n' "$number"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    case "${1:-results}" in
        results) nightly_alert_main ;;
        decrease) nightly_alert_decrease ;;
        *) printf 'usage: nightly-alert-issue.sh [results|decrease]\n' >&2; exit 2 ;;
    esac
fi
