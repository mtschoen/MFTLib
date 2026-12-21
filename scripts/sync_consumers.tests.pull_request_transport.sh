#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2153,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Transport-level regression: real HTTP status handling and endpoint choice.
# Sourced by scripts/sync_consumers.tests.sh.

# --- transport-level regression: real HTTP status handling and endpoint choice
# The tests above fake find_open_pull_request_index and update_pull_request as
# whole functions, so they never exercise the real curl calls, the endpoint
# chosen, or the status codes the script compares against. These tests
# re-source the real script in a subshell, so find_open_pull_request_index,
# update_pull_request and refresh_existing_pull_request are their actual
# implementations, and fake only curl itself, at the transport level.

run_transport_test() {
	# run_transport_test <old_endpoint_pr_number> <open_prs_json> <repo>
	# <base_branch> <paths>: runs in a subshell of its own ($(...) below), so
	# every assignment here, including the source below re-establishing
	# BRANCH, SHORT_SHA and NEW_SHA as globals inside that subshell, is local
	# to it and never reaches the rest of this file; `local` here only
	# silences shellcheck's SC2030/SC2031 cross-scope warnings, which
	# otherwise fire on unrelated later reads of the same names elsewhere in
	# this file.
	#
	# curl is faked to answer the three call shapes the real functions make:
	#   - PATCH .../pulls/{index} (update_pull_request; -o/-w and -X PATCH):
	#     answers 201, Gitea's real documented success code.
	#   - GET .../pulls?state=open&... (find_open_pull_request_index's list
	#     call; no -o/-w): answers with $open_prs_json, a JSON array of open
	#     pull requests, as real Gitea would once its state=open filter has
	#     already excluded anything merged or closed.
	#   - GET .../pulls/{base}/{head} (the retired, buggy per-pair lookup;
	#     -o/-w but no -X): answers 200 with pull request number
	#     $old_endpoint_pr_number, reproducing Gitea returning the oldest pull
	#     request for the pair regardless of state (sync-consumers job 92400
	#     on MFTLib push c029d31, which PATCHed file-wizard's long-merged PR
	#     441 instead of its open PR 478). The fixed script never calls this
	#     endpoint; a version that regresses back to calling it will reach
	#     this branch and PATCH the wrong pull request, exactly reproducing
	#     the incident.
	local old_endpoint_pr_number="$1" open_prs_json="$2" repo="$3" base_branch="$4" paths="$5"
	local BRANCH SHORT_SHA NEW_SHA SCRATCH

	# shellcheck source=scripts/sync_consumers.sh
	source "$SCRIPT_PATH"

	curl() {
		local output_file="" method="GET" url arg
		while [ $# -gt 0 ]; do
			arg="$1"
			case "$arg" in
			-o) output_file="$2"; shift 2 ;;
			-X) method="$2"; shift 2 ;;
			-H | --data-binary) shift 2 ;;
			-w) shift 2 ;;
			-sS | -sSf) shift ;;
			*) url="$arg"; shift ;;
			esac
		done

		if [ "$method" = "PATCH" ]; then
			printf '{"html_url": "https://fixture.invalid/schoen/%s/pulls/%s"}' "$FIXTURE_REPO_NAME" "${url##*/}" >"$output_file"
			printf '201'
			return 0
		fi

		case "$url" in
		*'?state=open'*)
			printf '%s' "$FIXTURE_OPEN_PRS_JSON"
			return 0
			;;
		*)
			printf '{"number": %s, "html_url": "https://fixture.invalid/schoen/%s/pulls/%s"}' \
				"$FIXTURE_OLD_ENDPOINT_PR_NUMBER" "$FIXTURE_REPO_NAME" "$FIXTURE_OLD_ENDPOINT_PR_NUMBER" >"$output_file"
			printf '200'
			return 0
			;;
		esac
	}

	FIXTURE_OLD_ENDPOINT_PR_NUMBER="$old_endpoint_pr_number"
	FIXTURE_OPEN_PRS_JSON="$open_prs_json"
	FIXTURE_REPO_NAME="$repo"
	auth_header="Authorization: token fixture-token"
	GITEA_URL="https://fixture.invalid"
	GITEA_OWNER="schoen"
	SHORT_SHA="abc123456789"
	NEW_SHA="abc123456789abc123456789abc123456789abc"
	SCRATCH="$(mktemp -d "$FIXTURE_ROOT/tmp.XXXXXXXXXX")" || return 1
	SUMMARY=()

	refresh_existing_pull_request "$repo" "$base_branch" "$paths"
	printf 'STATUS=%s\n' "$?"
	printf 'SUMMARY=%s\n' "${SUMMARY[*]}"
}

start_test "a PATCH answered with HTTP 201 (Gitea's documented success code) is recorded as updated, not failed"
TRANSPORT_SUMMARY="$(run_transport_test 42 \
	'[{"number": 42, "head": {"ref": "chore/mftlib-pin-bump"}}]' \
	consumer-refresh main external/MFTLib)"
assert_contains "$TRANSPORT_SUMMARY" "STATUS=0" "refresh_existing_pull_request succeeds against a real 201 PATCH response"
assert_contains "$TRANSPORT_SUMMARY" "SUMMARY=consumer-refresh" "the consumer is named in the recorded summary"
assert_contains "$TRANSPORT_SUMMARY" "updated" "the consumer is recorded as updated, not failed"

start_test "the open pull request is patched, not the oldest match the retired base/head endpoint would have returned"
TRANSPORT_SUMMARY="$(run_transport_test 441 \
	'[{"number": 478, "head": {"ref": "chore/mftlib-pin-bump"}}]' \
	file-wizard main external/MFTLib)"
assert_contains "$TRANSPORT_SUMMARY" "STATUS=0" "refresh_existing_pull_request succeeds"
assert_contains "$TRANSPORT_SUMMARY" "updated" "the consumer is recorded as updated"
assert_contains "$TRANSPORT_SUMMARY" "#478" "pull request 478, the open one, is patched"
assert_not_contains "$TRANSPORT_SUMMARY" "441" "pull request 441, the long-merged one, is never named as patched"
