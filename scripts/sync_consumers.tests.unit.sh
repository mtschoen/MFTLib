#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2153,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Unit tests: pure helpers and the refresh of an existing pull request.
# Sourced by scripts/sync_consumers.tests.sh.

# --- unit tests: pure helpers ----------------------------------------------
run_missing_server_test() {
	local BRANCH SELF_REPO_URL NEW_SHA SHORT_SHA GITEA_URL
	unset GITEA_URL
	# shellcheck source=scripts/sync_consumers.sh
	source "$SCRIPT_PATH"
	resolve_owner_uid() { printf 'UNEXPECTED_TRANSPORT' >&2; return 1; }
	main "$1"
}

start_test "missing server fails before transport"
( run_missing_server_test "$NEW_SHA" ) >"$RUN_STDOUT" 2>"$RUN_STDERR"
RUN_STATUS=$?
assert_equals 1 "$RUN_STATUS" "missing server exits nonzero"
assert_file_contains "$RUN_STDERR" 'GITEA_URL env var is required' "actionable input error"
assert_file_not_contains "$RUN_STDERR" 'UNEXPECTED_TRANSPORT' "no transport before validation"

start_test "normalize_repo_url drops scheme, userinfo, .git and case"
assert_equals "gitea.example.invalid/schoen/mftlib" \
	"$(normalize_repo_url "https://claude-code:secret@Gitea.Example.invalid/schoen/MFTLib.git")" \
	"normalizes an authenticated https url"
assert_equals "$FIXTURE_GITEA_LOWER/schoen/mftlib" \
	"$(normalize_repo_url "$FIXTURE_GITEA/schoen/MFTLib.git")" \
	"normalizes a local path url"

start_test "resolve_submodule_url matches git's own relative-url rule"
SUPER="https://gitea.example.invalid/schoen/file-wizard.git"
assert_equals "https://gitea.example.invalid/schoen/MFTLib.git" \
	"$(resolve_submodule_url "$SUPER" "../MFTLib.git")" "one level up stays inside the owner"
assert_equals "https://gitea.example.invalid/MFTLib.git" \
	"$(resolve_submodule_url "$SUPER" "../../MFTLib.git")" "two levels up leaves the owner"
assert_equals "https://gitea.example.invalid/schoen/file-wizard.git/MFTLib.git" \
	"$(resolve_submodule_url "$SUPER" "./MFTLib.git")" "dot-slash appends to the repo url"
assert_equals "MFTLib.git" \
	"$(resolve_submodule_url "$SUPER" "MFTLib.git")" "a bare name stays unresolved"
assert_equals "https://elsewhere.invalid/o/MFTLib.git" \
	"$(resolve_submodule_url "$SUPER" "https://elsewhere.invalid/o/MFTLib.git")" "an absolute url passes through"

start_test "parse_gitmodules reads path and url from every submodule section"
PARSED="$(printf '%s\n' \
	'[submodule "external/MFTLib"]' \
	'	path = external/MFTLib' \
	'	url = ../MFTLib.git' \
	'# a comment line' \
	'[submodule "vendor/other"]' \
	'	url = https://elsewhere.invalid/o/other.git' \
	'	path = "vendor/other"' | parse_gitmodules)"
assert_equals "$(printf 'external/MFTLib\t../MFTLib.git\nvendor/other\thttps://elsewhere.invalid/o/other.git')" \
	"$PARSED" "parses both sections, either key order, quotes and comments"

start_test "mftlib_submodule_paths matches only a submodule that resolves here"
CONSUMER_URL="$FIXTURE_GITEA/schoen/file-wizard.git"
gitmodules_for() { printf '[submodule "external/MFTLib"]\n\tpath = external/MFTLib\n\turl = %s\n' "$1"; }
assert_equals "external/MFTLib" \
	"$(mftlib_submodule_paths "$SELF_REPO_URL" "$CONSUMER_URL" "$(gitmodules_for "../MFTLib.git")")" \
	"matches the real consumer shape"
assert_equals "" \
	"$(mftlib_submodule_paths "$SELF_REPO_URL" "$CONSUMER_URL" "$(printf '[submodule "vendor/other"]\n\tpath = vendor/other\n\turl = ../other.git\n')")" \
	"ignores an unrelated submodule"
assert_equals "" \
	"$(mftlib_submodule_paths "$SELF_REPO_URL" "$CONSUMER_URL" "$(gitmodules_for "https://elsewhere.invalid/schoen/MFTLib.git")")" \
	"ignores a same-named repo on a different host"
assert_equals "" \
	"$(mftlib_submodule_paths "$SELF_REPO_URL" "$CONSUMER_URL" "$(gitmodules_for "../../MFTLib.git")")" \
	"ignores a relative url that resolves outside the owner"
assert_equals "" \
	"$(mftlib_submodule_paths "$SELF_REPO_URL" "$CONSUMER_URL" "")" \
	"ignores an empty .gitmodules"

# --- unit tests: existing pull request refresh ------------------------------
# refresh_existing_pull_request is the real, unstubbed script function; only
# the two helpers it calls (find_open_pull_request_index, update_pull_request)
# are faked above, so these tests exercise the actual detection-and-PATCH
# logic without needing a live Gitea server. FIND_PR_INDEX_EXIT follows
# find_open_pull_request_index's own contract: 0 success, 2 no open match, 3
# more than one open match, 1 any other failure.

start_test "an existing open pull request has its title and body refreshed to the new sha"
SHORT_SHA="${NEW_SHA:0:12}"
SUMMARY=()
: >"$FINALIZE_LOG"
: >"$FIND_PR_INDEX_LOG"
: >"$UPDATE_PR_LOG"
FIND_PR_INDEX_RESULT="42"
FIND_PR_INDEX_EXIT=0
UPDATE_PR_EXIT=0
UPDATE_PR_URL="$FIXTURE_GITEA/schoen/consumer-refresh/pulls/42"
refresh_existing_pull_request "consumer-refresh" "main" "external/MFTLib"
REFRESH_STATUS=$?
assert_equals "0" "$REFRESH_STATUS" "reports success"
assert_file_contains "$FIND_PR_INDEX_LOG" "consumer-refresh|main|$BRANCH" \
	"looks up the existing pull request by repo, base branch and head branch"
read_capture UPDATE_PR_CALLS "$UPDATE_PR_LOG"
assert_contains "$UPDATE_PR_CALLS" \
	"consumer-refresh|42|chore: bump MFTLib pin to $SHORT_SHA|## Problem" \
	"PATCHes the existing pull request with a title naming the new sha and a body that opens with a Problem section"
assert_contains "$UPDATE_PR_CALLS" \
	"Automated update of the external/MFTLib submodule gitlink to $NEW_SHA by sync-consumers." \
	"the refreshed body names the new sha"
assert_contains "$UPDATE_PR_CALLS" "The pin follows MFTLib \`main\`." \
	"the refreshed body states only that the pin follows MFTLib main"
assert_not_contains "$UPDATE_PR_CALLS" "consumer CI exercises" \
	"the refreshed body makes no claim about consumer CI coverage"
assert_not_contains "$UPDATE_PR_CALLS" "its build and tests ran against a stale library" \
	"the refreshed body makes no claim about consumer build and test coverage"
assert_contains "${SUMMARY[*]}" "updated" "records the refresh as updated"
assert_contains "${SUMMARY[*]}" "#42" "names the pull request index in the summary"
assert_file_contains "$FINALIZE_LOG" "consumer-refresh|main|42|" \
	"labels and requests auto-merge on the refreshed pull request"

start_test "a failed PATCH on an existing pull request is reported as failed, not swallowed"
SUMMARY=()
: >"$FINALIZE_LOG"
: >"$FIND_PR_INDEX_LOG"
: >"$UPDATE_PR_LOG"
FIND_PR_INDEX_RESULT="42"
FIND_PR_INDEX_EXIT=0
UPDATE_PR_EXIT=1
refresh_existing_pull_request "consumer-refresh" "main" "external/MFTLib"
REFRESH_STATUS=$?
assert_equals "1" "$REFRESH_STATUS" "reports failure"
assert_contains "${SUMMARY[*]}" "failed" "records the failed PATCH"
assert_contains "${SUMMARY[*]}" "consumer-refresh" "names the repo in the summary"
assert_file_equals "" "$FINALIZE_LOG" "never labels or auto-merges after a failed PATCH"

start_test "zero open pull requests on a 409 is a contradiction: recorded as failed, never patched"
SUMMARY=()
: >"$FINALIZE_LOG"
: >"$FIND_PR_INDEX_LOG"
: >"$UPDATE_PR_LOG"
FIND_PR_INDEX_RESULT=""
FIND_PR_INDEX_EXIT=2
refresh_existing_pull_request "consumer-refresh" "main" "external/MFTLib"
REFRESH_STATUS=$?
assert_equals "1" "$REFRESH_STATUS" "reports failure"
assert_contains "${SUMMARY[*]}" "failed" "records the failure"
assert_contains "${SUMMARY[*]}" "no pull request is open" "the summary explains why: none is open"
assert_file_equals "" "$UPDATE_PR_LOG" "never calls update_pull_request"
assert_file_equals "" "$FINALIZE_LOG" "never labels or auto-merges"

start_test "more than one open pull request matching the branch is a contradiction: recorded as failed, never guessed"
SUMMARY=()
: >"$FINALIZE_LOG"
: >"$FIND_PR_INDEX_LOG"
: >"$UPDATE_PR_LOG"
FIND_PR_INDEX_RESULT=""
FIND_PR_INDEX_EXIT=3
refresh_existing_pull_request "consumer-refresh" "main" "external/MFTLib"
REFRESH_STATUS=$?
assert_equals "1" "$REFRESH_STATUS" "reports failure"
assert_contains "${SUMMARY[*]}" "failed" "records the failure"
assert_contains "${SUMMARY[*]}" "more than one pull request is open" "the summary explains why: more than one is open"
assert_file_equals "" "$UPDATE_PR_LOG" "never calls update_pull_request"
assert_file_equals "" "$FINALIZE_LOG" "never labels or auto-merges"

start_test "the append path leaves the pull request title and body alone but still finalizes it"
SUMMARY=()
: >"$FINALIZE_LOG"
: >"$UPDATE_PR_LOG"
FIND_PR_INDEX_RESULT="42"
FIND_PR_INDEX_EXIT=0
PUSHED_HEAD_SHA="appendhead"
refresh_existing_pull_request "consumer-refresh" "main" "external/MFTLib" append
REFRESH_STATUS=$?
assert_equals "0" "$REFRESH_STATUS" "reports success"
assert_file_equals "" "$UPDATE_PR_LOG" "never PATCHes the title or body"
assert_file_contains "$FINALIZE_LOG" "consumer-refresh|main|42|appendhead" 	"labels and requests auto-merge for the moved head"
assert_contains "${SUMMARY[*]}" "path=append" "the summary names the append path"
