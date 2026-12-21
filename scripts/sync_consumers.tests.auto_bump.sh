#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2153,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Label and guarded auto-merge: real helpers against a fake Gitea at curl.
# Sourced by scripts/sync_consumers.tests.sh.

# --- label and guarded auto-merge: real helpers, fake Gitea at curl ---------
# run_auto_bump_test sources the real script in a subshell and fakes only curl.
# The fake keeps a call log ($AUTO_BUMP_CURL_LOG, one "METHOD url body" line per
# call) and answers from these variables, set by the caller:
#   FAKE_LABELS_JSON, FAKE_LABEL_CREATE_STATUS, FAKE_BRANCH_JSON,
#   FAKE_BRANCH_STATUS, FAKE_LABEL_APPLY_STATUS, FAKE_MERGE_STATUS,
#   FAKE_FAILURE_OPERATION, FAKE_FAILURE_MODE.

AUTO_BUMP_CURL_LOG="$FIXTURE_ROOT/auto_bump_curl.log"
FAKE_LABELS_JSON='[]'
FAKE_LABEL_CREATE_STATUS=201
FAKE_LABEL_APPLY_STATUS=200
FAKE_BRANCH_JSON='{}'
FAKE_BRANCH_STATUS=200
FAKE_MERGE_STATUS=201
FAKE_FAILURE_OPERATION=""
FAKE_FAILURE_MODE=""
PROTECTED_MAIN_JSON='{"name": "main", "enable_status_check": true, "status_check_contexts": ["*"]}'

run_auto_bump_test() {
	# run_auto_bump_test <function> <args...>: run one real script function
	# with curl faked, then print STATUS and the recorded SUMMARY.
	local BRANCH SHORT_SHA SCRATCH PUSHED_HEAD_SHA
	# shellcheck source=scripts/sync_consumers.sh
	source "$SCRIPT_PATH"

	curl() {
		local output_file="" method="GET" url="" body="" arg failure
		while [ $# -gt 0 ]; do
			arg="$1"
			case "$arg" in
			-o) output_file="$2"; shift 2 ;;
			-X) method="$2"; shift 2 ;;
			--data-binary) body="$2"; shift 2 ;;
			-H | -w) shift 2 ;;
			-sS | -sSf) shift ;;
			*) url="$arg"; shift ;;
			esac
		done
		printf '%s %s %s\n' "$method" "$url" "$body" >>"$AUTO_BUMP_CURL_LOG"
		failure=0
		case "$FAKE_FAILURE_OPERATION $method $url" in
		"label-lookup GET "*"/schoen/consumer-a/labels?"*) failure=1 ;;
		"label-create POST "*"/schoen/consumer-a/labels") failure=1 ;;
		"label-apply POST "*"/schoen/consumer-a/issues/"*"/labels") failure=1 ;;
		"merge POST "*"/schoen/consumer-a/pulls/"*"/merge") failure=1 ;;
		esac
		if [ "$failure" = "1" ]; then
			if [ "$FAKE_FAILURE_MODE" = "transport" ]; then
				printf 'simulated %s transport failure\n' "$FAKE_FAILURE_OPERATION" >&2
				return 7
			fi
			printf '{"message":"simulated failure"}' >"$output_file"
			printf '500'
			return 0
		fi
		case "$method $url" in
		"GET "*"/labels?"*)
			printf '%s' "$FAKE_LABELS_JSON" >"$output_file"
			printf '200'
			;;
		"POST "*"/issues/"*"/labels")
			printf '[]' >"$output_file"
			printf '%s' "$FAKE_LABEL_APPLY_STATUS"
			;;
		"POST "*"/labels")
			printf '{"id": 77, "name": "auto-bump"}' >"$output_file"
			printf '%s' "$FAKE_LABEL_CREATE_STATUS"
			;;
		"GET "*"/branches/"*)
			printf '%s' "$FAKE_BRANCH_JSON" >"$output_file"
			printf '%s' "$FAKE_BRANCH_STATUS"
			;;
		"POST "*"/merge")
			printf '{}' >"$output_file"
			printf '%s' "$FAKE_MERGE_STATUS"
			;;
		"POST "*"/schoen/consumer-a/pulls")
			printf '{"number": 31, "html_url": "https://fixture.invalid/schoen/consumer-a/pulls/31"}' >"$output_file"
			printf '201'
			;;
		*)
			printf '{}' >"$output_file"
			printf '404'
			;;
		esac
	}

	auth_header="Authorization: token fixture-token"
	GITEA_URL="https://fixture.invalid"
	GITEA_OWNER="schoen"
	BRANCH="chore/mftlib-pin-bump"
	SCRATCH="$(mktemp -d "$FIXTURE_ROOT/tmp.XXXXXXXXXX")" || return 1
	SUMMARY=()
	: >"$AUTO_BUMP_CURL_LOG"
	local target="$1"
	shift
	case "$target" in
	finalize_pull_request) finalize_pull_request "$@" ;;
	finalize_two_consumers) finalize_two_consumers "$@" ;;
	refresh_with_new_head) refresh_with_new_head "$@" ;;
	open_with_new_head) open_with_new_head "$@" ;;
	*) printf 'unknown auto-bump target: %s\n' "$target" >&2; return 1 ;;
	esac
	printf 'STATUS=%s\n' "$?"
	printf 'SUMMARY=%s\n' "${SUMMARY[*]}"
}

HEAD_ONE="1111111111111111111111111111111111111111"
HEAD_TWO="2222222222222222222222222222222222222222"

start_test "an existing auto-bump label is reused, applied by id, and auto-merge is requested when the base rule has status checks"
FAKE_LABELS_JSON='[{"id": 5, "name": "bug"}, {"id": 9, "name": "auto-bump"}]'
FAKE_BRANCH_JSON="$PROTECTED_MAIN_JSON"
FAKE_MERGE_STATUS=201
AUTO_BUMP_OUTPUT="$(run_auto_bump_test finalize_pull_request consumer-a main 12 "$HEAD_ONE")"
read_capture AUTO_BUMP_CALLS "$AUTO_BUMP_CURL_LOG"
assert_contains "$AUTO_BUMP_OUTPUT" "STATUS=0" "never fails the fan-out"
assert_contains "$AUTO_BUMP_OUTPUT" "auto-merge requested" "records the auto-merge request"
assert_not_contains "$AUTO_BUMP_OUTPUT" "warning" "records no warning"
assert_not_contains "$AUTO_BUMP_CALLS" "POST https://fixture.invalid/api/v1/repos/schoen/consumer-a/labels" "does not create a label that exists"
assert_contains "$AUTO_BUMP_CALLS" 'issues/12/labels {"labels":[9]}' "applies the existing label id"
assert_contains "$AUTO_BUMP_CALLS" "pulls/12/merge" "requests the merge schedule"
assert_contains "$AUTO_BUMP_CALLS" '"head_commit_id":"'"$HEAD_ONE"'"' "checks the merge payload carries the pushed head sha"
assert_contains "$AUTO_BUMP_CALLS" '"merge_when_checks_succeed":true' "asks to merge when checks succeed"
assert_contains "$AUTO_BUMP_CALLS" '"Do":"squash"' "squash merges"
assert_contains "$AUTO_BUMP_CALLS" '"delete_branch_after_merge":true' "deletes the bump branch after merging"

start_test "a missing auto-bump label is created, then applied"
FAKE_LABELS_JSON='[{"id": 5, "name": "bug"}]'
FAKE_BRANCH_JSON="$PROTECTED_MAIN_JSON"
AUTO_BUMP_OUTPUT="$(run_auto_bump_test finalize_pull_request consumer-a main 12 "$HEAD_ONE")"
read_capture AUTO_BUMP_CALLS "$AUTO_BUMP_CURL_LOG"
assert_contains "$AUTO_BUMP_CALLS" "POST https://fixture.invalid/api/v1/repos/schoen/consumer-a/labels" "creates the label"
assert_contains "$AUTO_BUMP_CALLS" "Opened by an automatic dependency bump; merges itself on green CI" "uses the label description"
assert_contains "$AUTO_BUMP_CALLS" 'issues/12/labels {"labels":[77]}' "applies the id of the created label"
assert_not_contains "$AUTO_BUMP_OUTPUT" "warning" "records no warning"

SKIP_TEXT="auto-merge skipped: main does not require all status checks (*)"

start_test "auto-merge is skipped when the status check list names checks but lacks the * pattern"
FAKE_LABELS_JSON='[{"id": 9, "name": "auto-bump"}]'
FAKE_BRANCH_JSON='{"name": "main", "enable_status_check": true, "status_check_contexts": ["ci/build", "ci/test"]}'
AUTO_BUMP_OUTPUT="$(run_auto_bump_test finalize_pull_request consumer-a main 12 "$HEAD_ONE")"
read_capture AUTO_BUMP_CALLS "$AUTO_BUMP_CURL_LOG"
assert_contains "$AUTO_BUMP_OUTPUT" "$SKIP_TEXT" "records the skip"
assert_contains "$AUTO_BUMP_CALLS" 'issues/12/labels' "still labels the pull request"
assert_contains "$AUTO_BUMP_CALLS" '/branches/main' "reads the branch, not branch_protections"
assert_not_contains "$AUTO_BUMP_CALLS" "branch_protections" "never calls branch_protections"
assert_not_contains "$AUTO_BUMP_CALLS" "/merge" "never calls the merge endpoint"

start_test "auto-merge is skipped when enable_status_check is false, even with the * pattern"
FAKE_BRANCH_JSON='{"name": "main", "enable_status_check": false, "status_check_contexts": ["*"]}'
AUTO_BUMP_OUTPUT="$(run_auto_bump_test finalize_pull_request consumer-a main 12 "$HEAD_ONE")"
assert_contains "$AUTO_BUMP_OUTPUT" "$SKIP_TEXT" "skips when status checks are disabled"
assert_file_not_contains "$AUTO_BUMP_CURL_LOG" "/merge" "no merge call with checks disabled"

start_test "auto-merge is skipped when no contexts are configured"
FAKE_BRANCH_JSON='{"name": "main", "enable_status_check": true, "status_check_contexts": []}'
AUTO_BUMP_OUTPUT="$(run_auto_bump_test finalize_pull_request consumer-a main 12 "$HEAD_ONE")"
assert_contains "$AUTO_BUMP_OUTPUT" "$SKIP_TEXT" "skips with empty contexts"
assert_file_not_contains "$AUTO_BUMP_CURL_LOG" "/merge" "no merge call with empty contexts"

start_test "auto-merge is skipped when the branch cannot be read (non-200)"
FAKE_BRANCH_JSON='{"message": "forbidden"}'
FAKE_BRANCH_STATUS=403
AUTO_BUMP_OUTPUT="$(run_auto_bump_test finalize_pull_request consumer-a main 12 "$HEAD_ONE")"
assert_contains "$AUTO_BUMP_OUTPUT" "could not read branch main" "records why it skipped"
assert_file_not_contains "$AUTO_BUMP_CURL_LOG" "/merge" "never guesses; no merge call"
FAKE_BRANCH_STATUS=200

finalize_two_consumers() {
	local first_status
	finalize_pull_request consumer-a main 12 "$HEAD_ONE"
	first_status=$?
	finalize_pull_request consumer-b main 12 "$HEAD_TWO"
	return "$first_status"
}

for OPERATION in label-lookup label-create label-apply merge; do
	for MODE in http transport; do
		start_test "a $OPERATION $MODE failure warns and the second consumer still processes"
		FAKE_FAILURE_OPERATION="$OPERATION"
		FAKE_FAILURE_MODE="$MODE"
		FAKE_LABELS_JSON='[{"id": 9, "name": "auto-bump"}]'
		if [ "$OPERATION" = "label-create" ]; then
			FAKE_LABELS_JSON='[{"id": 5, "name": "bug"}]'
		fi
		FAKE_BRANCH_JSON="$PROTECTED_MAIN_JSON"
		AUTO_BUMP_OUTPUT="$(run_auto_bump_test finalize_two_consumers)"
		read_capture AUTO_BUMP_CALLS "$AUTO_BUMP_CURL_LOG"
		printf -v warning_row '%-28s %-18s' consumer-a warning
		printf -v success_row '%-28s %-18s' consumer-b auto-bump
		if [ "$OPERATION" = "merge" ]; then
			if [ "$MODE" = "http" ]; then
				EXPECTED_DETAIL="warning: auto-merge request returned 500"
			else
				EXPECTED_DETAIL="warning: auto-merge request returned curl-error"
			fi
		else
			EXPECTED_DETAIL="warning: could not apply label auto-bump to PR #12"
		fi
		assert_contains "$AUTO_BUMP_OUTPUT" "STATUS=0" "still returns success"
		assert_contains "$AUTO_BUMP_OUTPUT" "$warning_row" "records a warning row for the first consumer"
		assert_contains "$AUTO_BUMP_OUTPUT" "$EXPECTED_DETAIL" "records the failure detail"
		assert_contains "$AUTO_BUMP_OUTPUT" "$success_row" "records success for the second consumer"
		assert_contains "$AUTO_BUMP_CALLS" "consumer-a/pulls/12/merge" "still requests the first consumer merge"
		assert_contains "$AUTO_BUMP_CALLS" "consumer-b/pulls/12/merge" "processes the second consumer"
	done
done
FAKE_FAILURE_OPERATION=""
FAKE_FAILURE_MODE=""

start_test "a pull request number that cannot be read is a recorded warning with no API calls"
AUTO_BUMP_OUTPUT="$(run_auto_bump_test finalize_pull_request consumer-a main "" "$HEAD_ONE")"
assert_contains "$AUTO_BUMP_OUTPUT" "could not read the pull request number" "records the warning"
assert_file_equals "" "$AUTO_BUMP_CURL_LOG" "makes no calls"

start_test "a refreshed pull request re-requests auto-merge with the new head sha"
refresh_with_new_head() {
	find_open_pull_request_index() { printf '42'; }
	update_pull_request() { printf 'https://fixture.invalid/schoen/consumer-a/pulls/42'; }
	SHORT_SHA="aaaaaaaaaaaa"
	PUSHED_HEAD_SHA="$HEAD_TWO"
	refresh_existing_pull_request consumer-a main external/MFTLib
}
FAKE_LABELS_JSON='[{"id": 9, "name": "auto-bump"}]'
FAKE_BRANCH_JSON="$PROTECTED_MAIN_JSON"
AUTO_BUMP_OUTPUT="$(run_auto_bump_test refresh_with_new_head)"
read_capture AUTO_BUMP_CALLS "$AUTO_BUMP_CURL_LOG"
assert_contains "$AUTO_BUMP_OUTPUT" "STATUS=0" "refresh succeeds"
assert_contains "$AUTO_BUMP_CALLS" 'issues/42/labels {"labels":[9]}' "labels the refreshed pull request"
assert_contains "$AUTO_BUMP_CALLS" "pulls/42/merge" "re-requests auto-merge"
assert_contains "$AUTO_BUMP_CALLS" '"head_commit_id":"'"$HEAD_TWO"'"' "uses the newly pushed head sha"

start_test "a newly opened pull request is labeled and auto-merged using the number Gitea returned"
open_with_new_head() {
	PUSHED_HEAD_SHA="$HEAD_ONE"
	SHORT_SHA="aaaaaaaaaaaa"
	open_pull_request consumer-a main external/MFTLib
}
AUTO_BUMP_OUTPUT="$(run_auto_bump_test open_with_new_head)"
read_capture AUTO_BUMP_CALLS "$AUTO_BUMP_CURL_LOG"
assert_contains "$AUTO_BUMP_OUTPUT" "STATUS=0" "open succeeds"
assert_contains "$AUTO_BUMP_CALLS" 'issues/31/labels' "labels the new pull request"
assert_contains "$AUTO_BUMP_CALLS" 'by sync-consumers.","labels":[9]}' "includes the existing label in the creation payload"
assert_contains "$AUTO_BUMP_CALLS" "pulls/31/merge" "requests auto-merge for the new pull request"
assert_contains "$AUTO_BUMP_CALLS" '"head_commit_id":"'"$HEAD_ONE"'"' "checks the merge payload carries the pushed head"

start_test "a newly opened pull request creates and includes a missing auto-bump label"
FAKE_LABELS_JSON='[{"id": 5, "name": "bug"}]'
AUTO_BUMP_OUTPUT="$(run_auto_bump_test open_with_new_head)"
read_capture AUTO_BUMP_CALLS "$AUTO_BUMP_CURL_LOG"
assert_contains "$AUTO_BUMP_OUTPUT" "STATUS=0" "open succeeds"
assert_contains "$AUTO_BUMP_CALLS" "POST https://fixture.invalid/api/v1/repos/schoen/consumer-a/labels" "creates the missing label"
assert_contains "$AUTO_BUMP_CALLS" 'by sync-consumers.","labels":[77]}' "includes the created label in the creation payload"
assert_contains "$AUTO_BUMP_CALLS" 'issues/31/labels {"labels":[77]}' "keeps the idempotent label application"
