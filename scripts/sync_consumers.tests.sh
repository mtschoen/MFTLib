#!/usr/bin/env bash
# Tests for scripts/sync_consumers.sh. Runs entirely against local fixture
# repositories built with git init, with every Gitea transport call stubbed, so
# it needs no network and no token. Run: bash scripts/sync_consumers.tests.sh
# One harness shares the isolated Git fixtures and transport doubles across the
# unit and end-to-end cases.
#
# The fixtures mirror the fleet layout that matters: the consumer sits beside
# MFTLib under one owner directory and pins it with the relative submodule url
# ../MFTLib.git, exactly as schoen/file-wizard and schoen/git-wizard do. That
# makes the relative-url resolution under test the real production shape rather
# than a stand-in for it.

set -u
set -o pipefail

SCRIPT_DIRECTORY="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT_PATH="$SCRIPT_DIRECTORY/sync_consumers.sh"

FIXTURE_ROOT="$(mktemp -d)"
FIXTURE_GITEA="$FIXTURE_ROOT/gitea"
FIXTURE_WORK="$FIXTURE_ROOT/work"
PR_LOG="$FIXTURE_ROOT/pull_requests.log"
RUN_STDOUT="$FIXTURE_ROOT/stdout.txt"
RUN_STDERR="$FIXTURE_ROOT/stderr.txt"
RUN_STATUS=0

TESTS_RUN=0
FAILURES=0
CURRENT_TEST=""

cleanup() { rm -rf "$FIXTURE_ROOT"; }
trap cleanup EXIT

# Fixture Git isolation. Every git command below must touch only the owned
# local remotes and commit as the fixture identity, whatever the caller exported:
# a parent GIT_CONFIG_COUNT block can set remote.origin.pushurl and turn the
# "offline" seeding pushes into pushes to a real forge (issue 856). The identity
# lives in an owned global config, not in GIT_AUTHOR_* variables, because the
# script under test sets its bot identity with git config user.name.
isolate_git_environment() {
	local variable
	for variable in $(compgen -v | grep -E '^(GIT_CONFIG_(KEY|VALUE)_[0-9]+|GIT_(AUTHOR|COMMITTER)_(NAME|EMAIL|DATE))$'); do
		unset "$variable"
	done
	unset GIT_CONFIG GIT_CONFIG_COUNT GIT_CONFIG_PARAMETERS GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE \
		GIT_SSH GIT_SSH_COMMAND GIT_ASKPASS
	export HOME="$FIXTURE_ROOT/home"
	export XDG_CONFIG_HOME="$HOME/.config"
	mkdir -p "$XDG_CONFIG_HOME"
	export GIT_CONFIG_GLOBAL="$HOME/gitconfig"
	export GIT_CONFIG_NOSYSTEM=1
	export GIT_TERMINAL_PROMPT=0
	git config --file "$GIT_CONFIG_GLOBAL" user.name fixture
	git config --file "$GIT_CONFIG_GLOBAL" user.email fixture@example.invalid
}
isolate_git_environment

start_test() {
	CURRENT_TEST="$1"
	TESTS_RUN=$((TESTS_RUN + 1))
	printf '%s\n' "--- $1"
}

fail_assertion() {
	FAILURES=$((FAILURES + 1))
	printf 'FAIL [%s] %s\n' "$CURRENT_TEST" "$1" >&2
}

assert_equals() {
	# assert_equals <expected> <actual> <label>
	if [ "$1" != "$2" ]; then
		fail_assertion "$3: expected '$1', got '$2'"
	else
		printf 'ok   %s\n' "$3"
	fi
}

assert_contains() {
	# assert_contains <haystack> <needle> <label>
	case "$1" in
	*"$2"*) printf 'ok   %s\n' "$3" ;;
	*) fail_assertion "$3: '$2' not found in output" ;;
	esac
}

assert_not_contains() {
	# assert_not_contains <haystack> <needle> <label>
	case "$1" in
	*"$2"*) fail_assertion "$3: '$2' unexpectedly found in output" ;;
	*) printf 'ok   %s\n' "$3" ;;
	esac
}

# Match command substitution's trailing-newline trimming without a process.
read_capture() {
	local -n captured="$1"
	captured=''
	if [[ ! -r "$2" ]]; then fail_assertion "cannot read capture: $2"; return 1; fi
	IFS= read -r -d '' captured <"$2" || :
	while [[ $captured == *$'\n' ]]; do captured=${captured%$'\n'}; done
}

assert_file_contains() {
	local file_text
	read_capture file_text "$1" || return
	assert_contains "$file_text" "$2" "$3"
}

assert_file_not_contains() {
	local file_text
	read_capture file_text "$1" || return
	assert_not_contains "$file_text" "$2" "$3"
}

assert_file_equals() {
	local file_text
	read_capture file_text "$2" || return
	assert_equals "$1" "$file_text" "$3"
}

# --- fixtures ---------------------------------------------------------------

seed_bare_repo() {
	# seed_bare_repo <name>: create a bare repo with one commit on main.
	local name="$1"
	local bare="$FIXTURE_GITEA/schoen/$name.git"
	local work="$FIXTURE_WORK/$name-seed"
	mkdir -p "$FIXTURE_GITEA/schoen"
	git init -q --bare --initial-branch=main "$bare"
	git clone -q "$bare" "$work" 2>/dev/null
	(
		cd "$work" || exit 1
		git config user.name fixture
		git config user.email fixture@example.invalid
		echo seeded >README.md
		git add README.md
		git commit -qm "seed $name"
		git push -q origin HEAD:refs/heads/main
	)
}

append_mftlib_commit() {
	# append_mftlib_commit <text> [path]: add a commit to the fixture and echo its sha.
	# The default path is a consumer input (scripts/consumer_inputs.txt), so a
	# default commit always warrants a bump.
	local work="$FIXTURE_WORK/mftlib-work" path="${2:-MFTLib/history.txt}"
	if [ ! -d "$work" ]; then
		git clone -q "$FIXTURE_GITEA/schoen/MFTLib.git" "$work"
	fi
	(
		cd "$work" || exit 1
		git config user.name fixture
		git config user.email fixture@example.invalid
		mkdir -p "$(dirname "$path")"
		printf '%s\n' "$1" >>"$path"
		git add "$path"
		git commit -qm "change: $1"
		git push -q origin HEAD:refs/heads/main
		git rev-parse HEAD
	)
}

make_consumer() {
	# make_consumer <name> <gitlink_sha> <submodule_url>
	local name="$1" gitlink_sha="$2" submodule_url="$3"
	local work="$FIXTURE_WORK/$name-work"
	CONSUMER_NAMES+="$name "
	seed_bare_repo "$name"
	git clone -q "$FIXTURE_GITEA/schoen/$name.git" "$work" 2>/dev/null
	(
		cd "$work" || exit 1
		git config user.name fixture
		git config user.email fixture@example.invalid
		printf '[submodule "external/MFTLib"]\n\tpath = external/MFTLib\n\turl = %s\n' \
			"$submodule_url" >.gitmodules
		mkdir -p external
		git add .gitmodules
		git update-index --add --cacheinfo "160000,$gitlink_sha,external/MFTLib"
		git commit -qm "pin MFTLib at ${gitlink_sha:0:12}"
		git push -q origin HEAD:refs/heads/main
	)
}

make_plain_repo() {
	# make_plain_repo <name> [pin_sha]: a repo with no submodule. With pin_sha it
	# also carries a legacy .mftlib/pin file, the shape issue #194 reported.
	local name="$1" pin_sha="${2:-}"
	local work="$FIXTURE_WORK/$name-work"
	seed_bare_repo "$name"
	git clone -q "$FIXTURE_GITEA/schoen/$name.git" "$work" 2>/dev/null
	(
		cd "$work" || exit 1
		git config user.name fixture
		git config user.email fixture@example.invalid
		if [ -n "$pin_sha" ]; then
			mkdir -p .mftlib
			printf '%s\n' "$pin_sha" >.mftlib/pin
			git add .mftlib/pin
			git commit -qm "legacy pin file only"
			git push -q origin HEAD:refs/heads/main
		fi
	)
}

CONSUMER_NAMES=""

gitlink_of() {
	# gitlink_of <name> <branch>: echo the sha the external/MFTLib gitlink records.
	git --git-dir="$FIXTURE_GITEA/schoen/$1.git" ls-tree "$2" -- external/MFTLib | awk '{print $3}'
}

subject_of() {
	# subject_of <name> <branch>: echo the branch tip's commit subject.
	git --git-dir="$FIXTURE_GITEA/schoen/$1.git" log -1 --format=%s "$2"
}

# --- setup ------------------------------------------------------------------

mkdir -p "$FIXTURE_GITEA/schoen" "$FIXTURE_WORK"
seed_bare_repo MFTLib
OLD_SHA="$(append_mftlib_commit first)"
NEW_SHA="$(append_mftlib_commit second)"

# Probe mode for the isolation regression test: report who authored the seeded
# fixture history, then stop before any other test runs.
if [ "${1:-}" = "--print-fixture-identity" ]; then
	git --git-dir="$FIXTURE_GITEA/schoen/MFTLib.git" log -1 \
		--format='%an <%ae> / %cn <%ce>' main
	exit 0
fi

# shellcheck source=scripts/sync_consumers.sh
source "$SCRIPT_PATH"

GITEA_URL="$FIXTURE_GITEA"
GITEA_OWNER="schoen"
SELF_REPO="MFTLib"
export GITEA_TOKEN="fixture-token"
SELF_REPO_URL="$GITEA_URL/$GITEA_OWNER/$SELF_REPO"
# mktemp paths can contain uppercase, and normalize_repo_url lowercases, so
# expected values have to be lowercased the same way.
FIXTURE_GITEA_LOWER="$(printf '%s' "$FIXTURE_GITEA" | tr '[:upper:]' '[:lower:]')"

# --- transport stubs --------------------------------------------------------
# These must be defined after the source above: sourcing runs the script's own
# definitions, and the last definition of a bash function is the one that runs.
# Only the Gitea transport is replaced. Detection, the gitlink bump, the clone,
# the commit and the push all execute for real against the local fixtures.

resolve_owner_uid() { printf '1'; }

authed_url() { printf '%s' "$1"; }

resolve_bot_identity() {
	BOT_LOGIN="claude-code"
	BOT_EMAIL="claude-code@example.invalid"
}

list_consumer_candidates() {
	local name
	for name in $FIXTURE_REPOS; do
		printf '%s\t%s\t%s\n' "$name" "main" "$FIXTURE_GITEA/schoen/$name.git"
	done
}

api_read_file() {
	local repo="$1" branch="$2" path="$3"
	local output
	if ! output="$(git --git-dir="$FIXTURE_GITEA/schoen/$repo.git" show "$branch:$path" 2>/dev/null)"; then
		return 2
	fi
	printf '%s' "$output"
}

api_read_gitlink_sha() {
	local repo="$1" branch="$2" path="$3"
	local entry entry_type sha
	entry="$(git --git-dir="$FIXTURE_GITEA/schoen/$repo.git" ls-tree "$branch" -- "$path" 2>/dev/null)"
	[ -n "$entry" ] || return 2
	read -r _ entry_type sha _ <<<"$entry"
	[ "$entry_type" = "commit" ] || return 1
	printf '%s' "$sha"
}

open_pull_request() {
	local repo="$1" base_branch="$2" paths="$3" bump_path="${4:-rebuild}"
	if [ "${FIXTURE_CREATE_CONFLICT:-false}" = true ] && [ -f "$FIXTURE_ROOT/$repo.open" ]; then
		refresh_existing_pull_request "$@"
		return $?
	fi
	: >"$FIXTURE_ROOT/$repo.open"
	printf '%s|%s|%s|%s|%s\n' "$repo" "$base_branch" "$BRANCH" "${paths//$'\n'/,}" "$bump_path" >>"$PR_LOG"
	record "$repo" "updated" "PR opened (fixture)"
	return 0
}

# Fakes for the two helpers refresh_existing_pull_request calls, used by the
# unit tests below that exercise the real refresh_existing_pull_request. Each
# call is logged so a test can assert on the arguments it was given, and each
# outcome is controlled by the FIND_PR_INDEX_* / UPDATE_PR_* variables the
# test sets beforehand. FIND_PR_INDEX_EXIT follows find_open_pull_request_index's
# own contract: 0 success, 2 no open match, 3 more than one open match, 1 any
# other failure.

FIND_PR_INDEX_LOG="$FIXTURE_ROOT/find_pr_index.log"
FIND_PR_INDEX_RESULT=""
FIND_PR_INDEX_EXIT=0
find_open_pull_request_index() {
	printf '%s|%s|%s\n' "$1" "$2" "$3" >>"$FIND_PR_INDEX_LOG"
	if [ "$FIND_PR_INDEX_EXIT" -eq 0 ] && [ -z "$FIND_PR_INDEX_RESULT" ]; then
		[ -f "$FIXTURE_ROOT/$1.open" ] || return 2
		printf '1'
		return 0
	fi
	printf '%s' "$FIND_PR_INDEX_RESULT"
	return "$FIND_PR_INDEX_EXIT"
}

UPDATE_PR_LOG="$FIXTURE_ROOT/update_pr.log"
UPDATE_PR_EXIT=0
UPDATE_PR_URL=""
update_pull_request() {
	printf '%s|%s|%s|%s\n' "$1" "$2" "$3" "$4" >>"$UPDATE_PR_LOG"
	[ "$UPDATE_PR_EXIT" -eq 0 ] || return "$UPDATE_PR_EXIT"
	printf '%s' "$UPDATE_PR_URL"
}

# finalize_pull_request has its own transport-level tests further down; here it
# is only logged, so the refresh and integration tests never reach the network.
FINALIZE_LOG="$FIXTURE_ROOT/finalize.log"
finalize_pull_request() {
	printf '%s|%s|%s|%s\n' "$1" "$2" "$3" "$4" >>"$FINALIZE_LOG"
}

write_expected_list() {
	# write_expected_list <file> <names>: a list file with a comment header and
	# one line per space separated name.
	local file="$1" names="$2" name
	{
		printf '# fixture expected consumers\n'
		for name in $names; do
			printf '%s\n' "$name"
		done
	} >"$file"
}

default_expected_names() {
	# default_expected_names: the consumer fixtures among FIXTURE_REPOS.
	local name expected=""
	for name in $FIXTURE_REPOS; do
		case " $CONSUMER_NAMES " in
		*" $name "*) expected+="$name " ;;
		esac
	done
	printf '%s' "$expected"
}

run_sync_listing() {
	# run_sync_listing <names> <new_sha>: run main in a subshell against a list
	# file naming exactly <names>, capturing streams and status.
	: >"$PR_LOG"
	write_expected_list "$FIXTURE_ROOT/expected_consumers.txt" "$1"
	( EXPECTED_CONSUMERS_FILE="$FIXTURE_ROOT/expected_consumers.txt" main "$2" ) >"$RUN_STDOUT" 2>"$RUN_STDERR"
	RUN_STATUS=$?
}

run_sync() {
	# run_sync <new_sha>: run_sync_listing with the consumer fixtures as the list.
	run_sync_listing "$(default_expected_names)" "$1"
}

bump_branch_refs_of() {
	# bump_branch_refs_of <name>: echo any pin-bump branch the fixture holds.
	git --git-dir="$FIXTURE_GITEA/schoen/$1.git" for-each-ref --format='%(refname)' "refs/heads/$BRANCH"
}

# --- unit tests: pure helpers ----------------------------------------------
start_test "missing server fails before transport"
(
    unset GITEA_URL
    source "$SCRIPT_PATH"
    resolve_owner_uid() { printf 'UNEXPECTED_TRANSPORT' >&2; return 1; }
    main "$NEW_SHA"
) >"$RUN_STDOUT" 2>"$RUN_STDERR"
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
assert_contains "$UPDATE_PR_CALLS" 'The pin follows MFTLib `main`.' \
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
	"$@"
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
	# Wrap the fake curl so the pulls POST answers 201 with a number.
	eval "$(declare -f curl | sed '1s/curl/fake_label_curl/')"
	curl() {
		local arg previous="" method="GET" output_file="" body=""
		for arg in "$@"; do
			[ "$previous" = "-o" ] && output_file="$arg"
			[ "$previous" = "-X" ] && method="$arg"
			[ "$previous" = "--data-binary" ] && body="$arg"
			previous="$arg"
		done
		case "${method} ${*: -1}" in
		"POST "*"/schoen/consumer-a/pulls")
			printf '%s %s %s\n' "$method" "${*: -1}" "$body" >>"$AUTO_BUMP_CURL_LOG"
			printf '{"number": 31, "html_url": "https://fixture.invalid/schoen/consumer-a/pulls/31"}' >"$output_file"
			printf '201'
			;;
		*) fake_label_curl "$@" ;;
		esac
	}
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

# --- bot identity: real resolve_bot_identity against a faked /api/v1/user ---

run_identity_test() {
	# run_identity_test <user_status> <user_json>: run the real function with
	# curl faked, then print STATUS, LOGIN and EMAIL.
	local SCRATCH
	# shellcheck source=scripts/sync_consumers.sh
	source "$SCRIPT_PATH"
	curl() {
		local output_file="" url="" arg
		while [ $# -gt 0 ]; do
			arg="$1"
			case "$arg" in
			-o) output_file="$2"; shift 2 ;;
			-H | -w) shift 2 ;;
			-sS | -sSf) shift ;;
			*) url="$arg"; shift ;;
			esac
		done
		printf '%s' "$FAKE_USER_JSON" >"$output_file"
		printf '%s' "$FAKE_USER_STATUS"
	}
	auth_header="Authorization: token fixture-token"
	GITEA_URL="https://fixture.invalid"
	SCRATCH="$(mktemp -d "$FIXTURE_ROOT/tmp.XXXXXXXXXX")" || return 1
	resolve_bot_identity
	printf 'STATUS=%s\nLOGIN=%s\nEMAIL=%s\n' "$?" "$BOT_LOGIN" "$BOT_EMAIL"
}

start_test "the bot identity is read from /api/v1/user"
FAKE_USER_STATUS=200
FAKE_USER_JSON='{"login": "claude-code", "email": "claude-code@example.invalid"}'
IDENTITY_OUTPUT="$(run_identity_test)"
assert_contains "$IDENTITY_OUTPUT" "STATUS=0" "succeeds"
assert_contains "$IDENTITY_OUTPUT" "LOGIN=claude-code" "reads the login"
assert_contains "$IDENTITY_OUTPUT" "EMAIL=claude-code@example.invalid" "reads the email"

start_test "a failed or incomplete /api/v1/user call fails instead of inventing an identity"
FAKE_USER_STATUS=401
FAKE_USER_JSON='{"message": "unauthorized"}'
IDENTITY_OUTPUT="$(run_identity_test)"
assert_contains "$IDENTITY_OUTPUT" "STATUS=1" "fails on a non-200"
FAKE_USER_STATUS=200
FAKE_USER_JSON='{"login": "claude-code", "email": ""}'
IDENTITY_OUTPUT="$(run_identity_test)"
assert_contains "$IDENTITY_OUTPUT" "STATUS=1" "fails on an empty email"

start_test "the run aborts before any bump when the bot identity cannot be read"
FIXTURE_REPOS="consumer-noid"
make_consumer consumer-noid "$OLD_SHA" "../MFTLib.git"
: >"$PR_LOG"
(
	resolve_bot_identity() { return 1; }
	main "$NEW_SHA"
) >"$RUN_STDOUT" 2>"$RUN_STDERR"
RUN_STATUS=$?
assert_equals "1" "$RUN_STATUS" "exits non-zero"
assert_file_contains "$RUN_STDERR" "refusing to author bump commits" "says why"
assert_file_equals "" "$PR_LOG" "opens no pull request"

# --- integration tests: full main run against fixture repos ----------------

FIND_PR_INDEX_RESULT=""
FIND_PR_INDEX_EXIT=0

start_test "a gitlink-only consumer gets a bump branch and a pull request"
FIXTURE_REPOS="consumer-a"
make_consumer consumer-a "$OLD_SHA" "../MFTLib.git"
run_sync "$NEW_SHA"
assert_equals "0" "$RUN_STATUS" "exits successfully"
assert_equals "$NEW_SHA" "$(gitlink_of consumer-a "$BRANCH")" "bump branch records the new sha"
assert_equals "$OLD_SHA" "$(gitlink_of consumer-a main)" "the default branch is untouched"
assert_equals "chore: bump MFTLib pin to ${NEW_SHA:0:12}" "$(subject_of consumer-a "$BRANCH")" "commit subject names the short sha"
assert_equals 'claude-code@example.invalid' \
    "$(git --git-dir="$FIXTURE_GITEA/schoen/consumer-a.git" log -1 --format=%ae "$BRANCH")" \
    "commit author email is the one read from the API"
assert_equals 'claude-code' \
    "$(git --git-dir="$FIXTURE_GITEA/schoen/consumer-a.git" log -1 --format=%an "$BRANCH")" \
    "commit author name is the login read from the API"
assert_equals 'claude-code@example.invalid' \
    "$(git --git-dir="$FIXTURE_GITEA/schoen/consumer-a.git" log -1 --format=%ce "$BRANCH")" \
    "committer email matches the author"
assert_file_contains "$PR_LOG" "consumer-a|main|$BRANCH|external/MFTLib" "a pull request was opened against main"
assert_file_contains "$RUN_STDOUT" "expected 1 consumers, matched 1 consumers" "the summary counts the expected and matched consumers"
assert_file_contains "$RUN_STDOUT" "consumer-a" "the summary names the repo"

start_test "an already current consumer is skipped without failing"
FIXTURE_REPOS="consumer-current"
make_consumer consumer-current "$NEW_SHA" "../MFTLib.git"
run_sync "$NEW_SHA"
assert_equals "0" "$RUN_STATUS" "exits successfully"
assert_file_contains "$RUN_STDOUT" "skipped" "reports the repo as skipped"
assert_file_equals "" "$PR_LOG" "opens no pull request"

start_test "a consumer with several stale gitlinks bumps each of them"
FIXTURE_REPOS="consumer-multi"
make_consumer consumer-multi "$OLD_SHA" "../MFTLib.git"
MULTI_WORK="$FIXTURE_WORK/consumer-multi-work"
(
	cd "$MULTI_WORK" || exit 1
	printf '[submodule "third_party/MFTLib"]\n\tpath = third_party/MFTLib\n\turl = ../MFTLib.git\n' >>.gitmodules
	mkdir -p third_party
	git add .gitmodules
	git update-index --add --cacheinfo "160000,$OLD_SHA,third_party/MFTLib"
	git commit -qm "second gitlink"
	git push -q origin HEAD:refs/heads/main
)
run_sync "$NEW_SHA"
assert_equals "0" "$RUN_STATUS" "exits successfully"
assert_equals "$NEW_SHA" "$(gitlink_of consumer-multi "$BRANCH")" "bumps external/MFTLib"
assert_equals "$NEW_SHA" \
	"$(git --git-dir="$FIXTURE_GITEA/schoen/consumer-multi.git" ls-tree "$BRANCH" -- third_party/MFTLib | awk '{print $3}')" \
	"bumps third_party/MFTLib"

start_test "exactly the listed consumers are matched and each is bumped"
FIXTURE_REPOS="consumer-pair-a consumer-pair-b bystander"
make_consumer consumer-pair-a "$OLD_SHA" "../MFTLib.git"
make_consumer consumer-pair-b "$OLD_SHA" "../MFTLib.git"
make_plain_repo bystander
run_sync "$NEW_SHA"
assert_equals "0" "$RUN_STATUS" "exits successfully"
assert_equals "$NEW_SHA" "$(gitlink_of consumer-pair-a "$BRANCH")" "bumps the first listed consumer"
assert_equals "$NEW_SHA" "$(gitlink_of consumer-pair-b "$BRANCH")" "bumps the second listed consumer"
assert_file_contains "$RUN_STDOUT" "examined 3 repos, expected 2 consumers, matched 2 consumers, attempted 2 bumps, 0 failed" \
	"the summary line carries the expected count"

start_test "a listed repository without a submodule fails the run and writes nothing"
FIXTURE_REPOS="listed-plain"
make_plain_repo listed-plain
run_sync_listing "listed-plain" "$NEW_SHA"
assert_equals "1" "$RUN_STATUS" "exits non-zero"
assert_file_contains "$RUN_STDERR" \
	"expected consumer listed-plain is listed in scripts/expected_consumers.txt but schoen/listed-plain has no MFTLib submodule gitlink on its default branch; if it no longer pins MFTLib by submodule, remove it from that list" \
	"names the listed repository and the way out"
assert_file_equals "" "$PR_LOG" "opens no pull request"
assert_equals "" "$(bump_branch_refs_of listed-plain)" "pushes no branch"

start_test "a listed legacy .mftlib/pin-only repo fails the run (issue #194)"
FIXTURE_REPOS="pin-only"
make_plain_repo pin-only "$OLD_SHA"
assert_equals "$OLD_SHA" \
	"$(git --git-dir="$FIXTURE_GITEA/schoen/pin-only.git" show "main:.mftlib/pin")" "the fixture carries a pin file"
run_sync_listing "pin-only" "$NEW_SHA"
assert_equals "1" "$RUN_STATUS" "exits non-zero on the shape the old script accepted"
assert_file_contains "$RUN_STDERR" "expected consumer pin-only is listed in scripts/expected_consumers.txt but schoen/pin-only has no MFTLib submodule gitlink" \
	"reports the missing submodule"
assert_equals "" "$(bump_branch_refs_of pin-only)" "pushes no branch"

start_test "a listed name that was never examined fails the run"
FIXTURE_REPOS="bystander"
run_sync_listing "ghost-repo" "$NEW_SHA"
assert_equals "1" "$RUN_STATUS" "exits non-zero"
assert_file_contains "$RUN_STDERR" \
	"expected consumer ghost-repo is listed in scripts/expected_consumers.txt but no repository named ghost-repo owned by schoen was examined; check the spelling and that the bot can read it" \
	"names the spelling check"
assert_file_equals "" "$PR_LOG" "opens no pull request"

start_test "a consumer found but not listed fails the run and writes nothing"
FIXTURE_REPOS="consumer-unlisted"
make_consumer consumer-unlisted "$OLD_SHA" "../MFTLib.git"
run_sync_listing "" "$NEW_SHA"
assert_equals "1" "$RUN_STATUS" "exits non-zero"
assert_file_contains "$RUN_STDERR" \
	"schoen/consumer-unlisted pins MFTLib with a submodule gitlink but is not listed in scripts/expected_consumers.txt; add consumer-unlisted to that file" \
	"tells the reader to add the name"
assert_equals "" "$(bump_branch_refs_of consumer-unlisted)" "pushes no branch"
assert_file_equals "" "$PR_LOG" "opens no pull request"

start_test "an unlisted consumer beside a listed one stops the listed one from being bumped"
FIXTURE_REPOS="consumer-listed consumer-stray"
make_consumer consumer-listed "$OLD_SHA" "../MFTLib.git"
make_consumer consumer-stray "$OLD_SHA" "../MFTLib.git"
(
	bump_discovered_consumers() { printf 'writer entered\n' >"$FIXTURE_ROOT/writer-entry"; }
	run_sync_listing "consumer-listed" "$NEW_SHA"
	printf '%s' "$RUN_STATUS" >"$FIXTURE_ROOT/mismatch-status"
)
read_capture RUN_STATUS "$FIXTURE_ROOT/mismatch-status"
assert_equals "1" "$RUN_STATUS" "exits non-zero"
assert_file_contains "$RUN_STDERR" "schoen/consumer-stray pins MFTLib with a submodule gitlink but is not listed" \
	"reports the unlisted consumer"
assert_equals "" "$(bump_branch_refs_of consumer-listed)" "the listed consumer is not bumped"
assert_file_equals "" "$PR_LOG" "opens no pull request"
assert_equals "no" "$([ -e "$FIXTURE_ROOT/writer-entry" ] && echo yes || echo no)" "does not enter the writer"

start_test "every mismatch is reported before the run exits"
FIXTURE_REPOS="listed-plain consumer-stray"
run_sync_listing "listed-plain ghost-repo" "$NEW_SHA"
assert_equals "1" "$RUN_STATUS" "exits non-zero"
assert_file_contains "$RUN_STDERR" "expected consumer listed-plain is listed" "reports the repository without a submodule"
assert_file_contains "$RUN_STDERR" "expected consumer ghost-repo is listed" "reports the unexamined name"
assert_file_contains "$RUN_STDERR" "schoen/consumer-stray pins MFTLib" "reports the unlisted consumer"

start_test "an empty list and no consumer is dormant: nothing to bump, exit zero"
FIXTURE_REPOS="no-submodules bystander"
make_plain_repo no-submodules
run_sync_listing "" "$NEW_SHA"
assert_equals "0" "$RUN_STATUS" "exits successfully"
assert_file_contains "$RUN_STDOUT" \
	"sync_consumers.sh: dormant: scripts/expected_consumers.txt lists no consumers and no repository owned by schoen pins MFTLib with a submodule gitlink; nothing to bump" \
	"prints the dormant line"
assert_file_contains "$RUN_STDOUT" "examined 2 repos, expected 0 consumers, matched 0 consumers, attempted 0 bumps, 0 failed" \
	"still prints the summary line"
assert_file_equals "" "$PR_LOG" "opens no pull request"
assert_equals "" "$(bump_branch_refs_of no-submodules)" "pushes no branch"

start_test "an empty list is dormant beside a repository whose submodule is not MFTLib"
FIXTURE_REPOS="other-submodule"
make_consumer other-submodule "$OLD_SHA" "../other-library.git"
run_sync_listing "" "$NEW_SHA"
assert_equals "0" "$RUN_STATUS" "exits successfully"
assert_file_contains "$RUN_STDOUT" "dormant: scripts/expected_consumers.txt lists no consumers" "prints the dormant line"
assert_equals "" "$(bump_branch_refs_of other-submodule)" "pushes no branch"
assert_file_equals "" "$PR_LOG" "opens no pull request"

start_test "a dormant run still fails when a repository could not be read"
FIXTURE_REPOS="unreadable-repo"
make_plain_repo unreadable-repo
(
	api_read_file() { return 1; }
	EXPECTED_CONSUMERS_FILE="$FIXTURE_ROOT/expected_consumers.txt"
	write_expected_list "$EXPECTED_CONSUMERS_FILE" ""
	main "$NEW_SHA"
) >"$RUN_STDOUT" 2>"$RUN_STDERR"
RUN_STATUS=$?
assert_equals "1" "$RUN_STATUS" "exits non-zero"
assert_file_not_contains "$RUN_STDOUT" "dormant:" "does not claim to be dormant"
assert_file_not_contains "$RUN_STDERR" "no MFTLib submodule gitlink" "an unreadable repository is not reported as missing a submodule"

# --- list reading ------------------------------------------------------------

LIST_FILE="$FIXTURE_ROOT/list-under-test.txt"
run_read_list() {
	# run_read_list <file>: capture read_expected_consumers output and status.
	read_expected_consumers "$1" "$SELF_REPO" >"$FIXTURE_ROOT/list-stdout.txt" 2>"$FIXTURE_ROOT/list-stderr.txt"
	LIST_STATUS=$?
	read_capture LIST_STDOUT "$FIXTURE_ROOT/list-stdout.txt"
	read_capture LIST_STDERR "$FIXTURE_ROOT/list-stderr.txt"
}

start_test "the list reader accepts comments, blank lines, CRLF endings and surrounding blanks"
printf '# header\r\n\r\n  file-wizard  \r\n\t# indented comment\r\ngit-wizard\r\n' >"$LIST_FILE"
run_read_list "$LIST_FILE"
assert_equals "0" "$LIST_STATUS" "reads the file"
assert_equals "$(printf 'file-wizard\ngit-wizard')" "$LIST_STDOUT" "yields the bare names in order"

start_test "the list reader treats a comment-only file as an empty list"
printf '# nothing expected\n' >"$LIST_FILE"
run_read_list "$LIST_FILE"
assert_equals "0" "$LIST_STATUS" "reads the file"
assert_equals "" "$LIST_STDOUT" "yields no names"

start_test "the list reader rejects a name with a slash"
printf '# header\nschoen/file-wizard\n' >"$LIST_FILE"
run_read_list "$LIST_FILE"
assert_equals "1" "$LIST_STATUS" "exits non-zero"
assert_contains "$LIST_STDERR" "$LIST_FILE:2: 'schoen/file-wizard' contains a slash" "names the file, line and reason"

start_test "the list reader rejects a name with embedded whitespace and a trailing comment"
printf '# header\nfile wizard\n' >"$LIST_FILE"
run_read_list "$LIST_FILE"
assert_equals "1" "$LIST_STATUS" "exits non-zero on an embedded space"
assert_contains "$LIST_STDERR" "$LIST_FILE:2: 'file wizard' contains whitespace" "names the file, line and reason"
printf '# header\nfile-wizard # consumer\n' >"$LIST_FILE"
run_read_list "$LIST_FILE"
assert_equals "1" "$LIST_STATUS" "exits non-zero on a trailing comment"

start_test "the list reader rejects a duplicate name"
printf '# header\nfile-wizard\ngit-wizard\nfile-wizard\n' >"$LIST_FILE"
run_read_list "$LIST_FILE"
assert_equals "1" "$LIST_STATUS" "exits non-zero"
assert_contains "$LIST_STDERR" "$LIST_FILE:4: 'file-wizard' is listed more than once" "names the file, line and reason"

start_test "the list reader rejects the self repository"
printf '# header\nMFTLib\n' >"$LIST_FILE"
run_read_list "$LIST_FILE"
assert_equals "1" "$LIST_STATUS" "exits non-zero"
assert_contains "$LIST_STDERR" "$LIST_FILE:2: 'MFTLib' is this repository" "names the file, line and reason"

start_test "the list reader rejects a missing file"
run_read_list "$FIXTURE_ROOT/no-such-list.txt"
assert_equals "1" "$LIST_STATUS" "exits non-zero"
assert_contains "$LIST_STDERR" "$FIXTURE_ROOT/no-such-list.txt: expected-consumers file is missing or unreadable" "names the file"

start_test "an invalid list fails the run before any transport call"
printf '# header\nschoen/file-wizard\n' >"$LIST_FILE"
(
	EXPECTED_CONSUMERS_FILE="$LIST_FILE"
	resolve_owner_uid() { printf 'UNEXPECTED_TRANSPORT' >&2; return 1; }
	main "$NEW_SHA"
) >"$RUN_STDOUT" 2>"$RUN_STDERR"
RUN_STATUS=$?
assert_equals "1" "$RUN_STATUS" "exits non-zero"
assert_file_contains "$RUN_STDERR" "$LIST_FILE:2:" "names the file and line"
assert_file_not_contains "$RUN_STDERR" "UNEXPECTED_TRANSPORT" "no transport before validation"

start_test "the tracked expected-consumers list parses"
run_read_list "$SCRIPT_DIRECTORY/expected_consumers.txt"
assert_equals "0" "$LIST_STATUS" "the real reader accepts the tracked file"

start_test "an unreadable gitlink fails the run beside a consumer that bumped cleanly"
FIXTURE_REPOS="consumer-broken consumer-a2"
make_consumer consumer-a2 "$OLD_SHA" "../MFTLib.git"
seed_bare_repo consumer-broken
CONSUMER_NAMES+="consumer-broken "
BROKEN_WORK="$FIXTURE_WORK/consumer-broken-work"
git clone -q "$FIXTURE_GITEA/schoen/consumer-broken.git" "$BROKEN_WORK" 2>/dev/null
(
	cd "$BROKEN_WORK" || exit 1
	git config user.name fixture
	git config user.email fixture@example.invalid
	printf '[submodule "external/MFTLib"]\n\tpath = external/MFTLib\n\turl = ../MFTLib.git\n' >.gitmodules
	git add .gitmodules
	git commit -qm "declares a submodule but commits no gitlink"
	git push -q origin HEAD:refs/heads/main
)
run_sync_listing "consumer-a2" "$NEW_SHA"
assert_equals "1" "$RUN_STATUS" "exits non-zero"
assert_file_contains "$RUN_STDOUT" "consumer-broken" "reports the broken repo"
assert_file_contains "$RUN_STDOUT" "is not a readable gitlink" "explains the failure"
assert_file_not_contains "$RUN_STDERR" "consumer-broken pins MFTLib" "does not report an unlisted consumer"
assert_file_not_contains "$RUN_STDERR" "expected consumer consumer-broken" "does not report a missing consumer"
assert_equals "$NEW_SHA" "$(gitlink_of consumer-a2 "$BRANCH")" "still bumps the healthy consumer"

# --- integration: rebuild versus append of an existing bump branch ----------

NEWER_SHA="$(append_mftlib_commit third)"
pr_paths_of() { tail -n 1 "$PR_LOG"; }
bump_tip_of() { git --git-dir="$FIXTURE_GITEA/schoen/$1.git" rev-parse "$BRANCH"; }

start_test "a bump branch holding only pin commits is rebuilt and force-pushed with a lease"
FIXTURE_REPOS="consumer-rebuild"
make_consumer consumer-rebuild "$OLD_SHA" "../MFTLib.git"
run_sync "$NEW_SHA"
FIRST_TIP="$(bump_tip_of consumer-rebuild)"
run_sync "$NEWER_SHA"
assert_equals "0" "$RUN_STATUS" "exits successfully"
assert_equals "$NEWER_SHA" "$(gitlink_of consumer-rebuild "$BRANCH")" "the branch records the newer sha"
assert_equals "1" 	"$(git --git-dir="$FIXTURE_GITEA/schoen/consumer-rebuild.git" rev-list --count "main..$BRANCH")" 	"the branch is rebuilt to a single commit on the default branch"
assert_contains "$(pr_paths_of)" "|rebuild" "the pull request step is told the rebuild path"
assert_not_contains "$(git --git-dir="$FIXTURE_GITEA/schoen/consumer-rebuild.git" rev-list "$BRANCH")" "$FIRST_TIP" 	"the superseded pin commit is gone from the branch"

start_test "a writer retry recovers a failed rebuild PATCH after a docs-only main advance"
FIXTURE_REPOS="consumer-refresh-retry"
make_consumer consumer-refresh-retry "$OLD_SHA" "../MFTLib.git"
run_sync "$NEW_SHA"
: >"$FINALIZE_LOG"
FIXTURE_CREATE_CONFLICT=true UPDATE_PR_EXIT=1 run_sync "$NEWER_SHA"
assert_equals "1" "$RUN_STATUS" "the first run reports the failed PATCH"
assert_file_contains "$RUN_STDOUT" "PR update (PATCH) failed" "reports the publication failure"
assert_equals "$NEWER_SHA" "$(gitlink_of consumer-refresh-retry "$BRANCH")" "the push landed before PATCH failed"
assert_file_equals "" "$FINALIZE_LOG" "failed PATCH does not request auto-merge"
RETRY_SHA="$(append_mftlib_commit retry-docs docs/retry.md)"
: >"$UPDATE_PR_LOG"
RUN_ATTEMPT=2 FIXTURE_CREATE_CONFLICT=true UPDATE_PR_EXIT=0 run_sync "$RETRY_SHA"
assert_equals "0" "$RUN_STATUS" "the writer retry succeeds"
assert_equals "$RETRY_SHA" "$(gitlink_of consumer-refresh-retry "$BRANCH")" "the retry pins the current main tip"
assert_file_contains "$UPDATE_PR_LOG" \
	"consumer-refresh-retry|1|chore: bump MFTLib pin to ${RETRY_SHA:0:12}|## Problem" \
	"refreshes the PR metadata after the docs-only advance"
assert_file_equals "consumer-refresh-retry|main|1|$(bump_tip_of consumer-refresh-retry)" "$FINALIZE_LOG" \
	"re-requests auto-merge with the updated bump head"

start_test "a same-pin retry refreshes the existing PR without pushing again"
RETRY_TIP="$(bump_tip_of consumer-refresh-retry)"
OBSERVED_PIN="$(gitlink_of consumer-refresh-retry "$BRANCH")"
# Reject all pushes so a retry must reuse the observed head.
printf '#!/bin/sh\nexit 1\n' >"$FIXTURE_GITEA/schoen/consumer-refresh-retry.git/hooks/pre-receive"
chmod +x "$FIXTURE_GITEA/schoen/consumer-refresh-retry.git/hooks/pre-receive"
: >"$UPDATE_PR_LOG"
: >"$FINALIZE_LOG"
RUN_ATTEMPT=2 UPDATE_PR_EXIT=0 run_sync "$OBSERVED_PIN"
assert_equals "0" "$RUN_STATUS" "the same-pin retry succeeds"
assert_equals "$RETRY_TIP" "$(bump_tip_of consumer-refresh-retry)" "the retry preserves the bump head"
assert_file_contains "$UPDATE_PR_LOG" \
	"consumer-refresh-retry|1|chore: bump MFTLib pin to ${OBSERVED_PIN:0:12}|## Problem" \
	"refreshes the PR metadata for the observed pin"
assert_file_equals "consumer-refresh-retry|main|1|$RETRY_TIP" "$FINALIZE_LOG" \
	"re-requests auto-merge with the observed bump head"

start_test "a bump branch carrying a foreign commit gets the pin appended without force"
FIXTURE_REPOS="consumer-append"
make_consumer consumer-append "$OLD_SHA" "../MFTLib.git"
run_sync "$NEW_SHA"
APPEND_WORK="$FIXTURE_WORK/consumer-append-fix"
git clone -q "$FIXTURE_GITEA/schoen/consumer-append.git" "$APPEND_WORK" 2>/dev/null
(
	cd "$APPEND_WORK" || exit 1
	git config user.name fixture
	git config user.email fixture@example.invalid
	git checkout -q "$BRANCH"
	echo fixed >crew-fix.txt
	git add crew-fix.txt
	git commit -qm "fix: compile against the new MFTLib"
	git push -q origin "HEAD:refs/heads/$BRANCH"
)
FIX_TIP="$(bump_tip_of consumer-append)"
run_sync "$NEWER_SHA"
assert_equals "0" "$RUN_STATUS" "exits successfully"
assert_equals "$NEWER_SHA" "$(gitlink_of consumer-append "$BRANCH")" "the branch records the newer sha"
assert_equals "$FIX_TIP" "$(git --git-dir="$FIXTURE_GITEA/schoen/consumer-append.git" rev-parse "$BRANCH~1")" 	"the new pin commit sits directly on the crew fix"
assert_equals "fixed" 	"$(git --git-dir="$FIXTURE_GITEA/schoen/consumer-append.git" show "$BRANCH:crew-fix.txt")" "the crew fix survives"
assert_contains "$(pr_paths_of)" "|append" "the pull request step is told the append path"

start_test "an append run whose branch already carries the new pin only re-requests auto-merge"
BEFORE_TIP="$(bump_tip_of consumer-append)"
: >"$UPDATE_PR_LOG"
: >"$FINALIZE_LOG"
run_sync "$NEWER_SHA"
assert_equals "0" "$RUN_STATUS" "exits successfully"
assert_equals "$BEFORE_TIP" "$(bump_tip_of consumer-append)" "the branch tip is unchanged"
assert_file_equals "" "$UPDATE_PR_LOG" "preserves append PR metadata"
assert_file_equals "consumer-append|main|1|$BEFORE_TIP" "$FINALIZE_LOG" "re-requests auto-merge for the unchanged head"

start_test "a rejected append push is a failure and is never retried with force"
FIXTURE_REPOS="consumer-reject"
make_consumer consumer-reject "$OLD_SHA" "../MFTLib.git"
run_sync "$NEW_SHA"
REJECT_WORK="$FIXTURE_WORK/consumer-reject-fix"
git clone -q "$FIXTURE_GITEA/schoen/consumer-reject.git" "$REJECT_WORK" 2>/dev/null
(
	cd "$REJECT_WORK" || exit 1
	git config user.name fixture
	git config user.email fixture@example.invalid
	git checkout -q "$BRANCH"
	echo fixed >crew-fix.txt
	git add crew-fix.txt
	git commit -qm "fix: compile against the new MFTLib"
	git push -q origin "HEAD:refs/heads/$BRANCH"
)
REJECT_TIP="$(bump_tip_of consumer-reject)"
# A pre-receive hook that refuses every update stands in for a concurrent push.
printf '#!/bin/sh
exit 1
' >"$FIXTURE_GITEA/schoen/consumer-reject.git/hooks/pre-receive"
chmod +x "$FIXTURE_GITEA/schoen/consumer-reject.git/hooks/pre-receive"
run_sync "$NEWER_SHA"
assert_equals "1" "$RUN_STATUS" "exits non-zero"
assert_file_contains "$RUN_STDOUT" "not retried with force" "the summary says force was not used"
assert_equals "$REJECT_TIP" "$(bump_tip_of consumer-reject)" "the branch tip is untouched"

start_test "fixture setup ignores inherited Git overrides and never pushes to a foreign remote"
# Issue 856: a parent environment that points remote.origin.pushurl elsewhere
# and exports author variables must not redirect the seeding pushes or rename
# the fixture author. The foreign remote is an owned local bare repository, so
# contact is observable as any ref appearing in it.
FOREIGN_REMOTE="$FIXTURE_ROOT/foreign-remote.git"
git init -q --bare --initial-branch=main "$FOREIGN_REMOTE"
# GIT_CONFIG is the target file of git config, so it must not capture fixture writes.
OWNED_CONFIG="$FIXTURE_ROOT/owned-config"
printf '[user]
	name = original-owner
	email = owner@example.invalid
' >"$OWNED_CONFIG"
read_capture OWNED_CONFIG_BEFORE "$OWNED_CONFIG"
PROBE_IDENTITY="$(
	GIT_CONFIG="$OWNED_CONFIG" GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=remote.origin.pushurl GIT_CONFIG_VALUE_0="$FOREIGN_REMOTE" \
		GIT_AUTHOR_NAME=intruder GIT_AUTHOR_EMAIL=intruder@example.invalid \
		GIT_COMMITTER_NAME=intruder GIT_COMMITTER_EMAIL=intruder@example.invalid \
		bash "$SCRIPT_DIRECTORY/sync_consumers.tests.sh" --print-fixture-identity 2>/dev/null
)"
assert_equals "fixture <fixture@example.invalid> / fixture <fixture@example.invalid>" \
	"$PROBE_IDENTITY" "seeded history is authored by the fixture identity"
assert_equals "" "$(git --git-dir="$FOREIGN_REMOTE" for-each-ref)" \
	"the foreign push destination was never contacted"
assert_file_equals "$OWNED_CONFIG_BEFORE" "$OWNED_CONFIG" 	"the inherited GIT_CONFIG file was left unchanged"

# --- settle gate and batching -----------------------------------------------

SETTLE_SCRIPT_PATH="$SCRIPT_DIRECTORY/settle_before_sync.sh"

# shellcheck source=scripts/settle_before_sync.sh
source "$SETTLE_SCRIPT_PATH"

SETTLE_SLEEP_LOG="$FIXTURE_ROOT/settle_sleep.log"
SETTLE_TIP_CALLS="$FIXTURE_ROOT/settle_tip_calls.log"
SETTLE_STDOUT="$FIXTURE_ROOT/settle_stdout.txt"
SETTLE_STDERR="$FIXTURE_ROOT/settle_stderr.txt"
SETTLE_STATUS=0

# The CLI case launches a separate Bash, and the end-to-end replay supplies its
# own origin reader. These doubles serve only the in-process settle cases.
settle_sleep() {
	printf '%s\n' "$1" >>"$SETTLE_SLEEP_LOG"
	return "$sleep_status"
}

settle_read_main_tip() {
	printf 'read\n' >>"$SETTLE_TIP_CALLS"
	printf '%s' "$tip_output"
	return "$tip_status"
}

run_settle_unit() {
	local env_mode="$1" sleep_status="$2" tip_status="$3" tip_output="$4"
	local MFTLIB_SYNC_SETTLE_SECONDS
	shift 4
	: >"$SETTLE_SLEEP_LOG"
	: >"$SETTLE_TIP_CALLS"
	unset MFTLIB_SYNC_SETTLE_SECONDS
	if [[ "$env_mode" != unset ]]; then export MFTLIB_SYNC_SETTLE_SECONDS="$env_mode"; fi
	settle_before_sync "$@" >"$SETTLE_STDOUT" 2>"$SETTLE_STDERR"
	SETTLE_STATUS=$?
}

SHA_A="bea6ca4f87ed2fbacab79a096a387cb00d02267a"
SHA_B="2222222222222222222222222222222222222222"
SHA_C="3333333333333333333333333333333333333333"
SHA_R="1f9f9527b22f0f561237491ca0d94185bee10d08"

start_test "settle_before_sync defaults to 900s, emits only the validated SHA on stdout, and logs to stderr"
run_settle_unit "unset" 0 0 "$(printf '%s\trefs/heads/main\n' "$SHA_A")"
assert_equals "0" "$SETTLE_STATUS" "exits successfully"
assert_file_equals "900" "$SETTLE_SLEEP_LOG" "waits the default 900 seconds"
assert_file_equals "$SHA_A" "$SETTLE_STDOUT" "stdout carries only the validated 40-hex SHA"
assert_file_contains "$SETTLE_STDERR" "waiting 900s" "stderr logs the wait window"
assert_file_contains "$SETTLE_STDERR" "selected refs/heads/main at $SHA_A" "stderr logs the selected SHA"
assert_file_not_contains "$SETTLE_STDERR" "fixture-token" "stderr logs no credentials"

start_test "settle_before_sync honors MFTLIB_SYNC_SETTLE_SECONDS override including zero and empty-as-default"
run_settle_unit "120" 0 0 "$(printf '%s\trefs/heads/main\n' "$SHA_B")"
assert_equals "0" "$SETTLE_STATUS" "accepts explicit override"
assert_file_equals "120" "$SETTLE_SLEEP_LOG" "waits the overridden duration"
assert_file_equals "$SHA_B" "$SETTLE_STDOUT" "emits the selected SHA"
run_settle_unit "0" 0 0 "$(printf '%s\trefs/heads/main\n' "$SHA_C")"
assert_equals "0" "$SETTLE_STATUS" "accepts zero seconds"
assert_file_equals "0" "$SETTLE_SLEEP_LOG" "passes zero to settle_sleep"
run_settle_unit "" 0 0 "$(printf '%s\trefs/heads/main\n' "$SHA_A")"
assert_equals "0" "$SETTLE_STATUS" "empty repository variable falls back to default"
assert_file_equals "900" "$SETTLE_SLEEP_LOG" "empty variable waits default 900 seconds"

start_test "settle_before_sync rejects invalid settle durations and unexpected arguments before waiting"
for BAD_SECONDS in "-1" "abc" "15m" "1.5" " 10" "9223372036854775808"; do
	run_settle_unit "$BAD_SECONDS" 0 0 "$(printf '%s\trefs/heads/main\n' "$SHA_A")"
	assert_equals "1" "$SETTLE_STATUS" "rejects MFTLIB_SYNC_SETTLE_SECONDS='$BAD_SECONDS'"
	assert_file_equals "" "$SETTLE_STDOUT" "emits no SHA for '$BAD_SECONDS'"
	assert_file_equals "" "$SETTLE_SLEEP_LOG" "never sleeps for '$BAD_SECONDS'"
	assert_file_equals "" "$SETTLE_TIP_CALLS" "never reads tip for '$BAD_SECONDS'"
done
run_settle_unit "0" 0 0 "$(printf '%s\trefs/heads/main\n' "$SHA_A")" "unexpected-arg"
assert_equals "1" "$SETTLE_STATUS" "rejects unexpected positional arguments"
assert_file_equals "" "$SETTLE_STDOUT" "emits no SHA on unexpected arguments"

start_test "settle_before_sync fails without emitting a SHA when the wait is interrupted or tip lookup fails or is malformed"
run_settle_unit "900" 143 0 "$(printf '%s\trefs/heads/main\n' "$SHA_A")"
assert_equals "1" "$SETTLE_STATUS" "interrupted wait fails"
assert_file_equals "" "$SETTLE_STDOUT" "interrupted wait emits no SHA"
assert_file_equals "" "$SETTLE_TIP_CALLS" "interrupted wait does not read tip"

run_settle_unit "0" 0 2 ""
assert_equals "1" "$SETTLE_STATUS" "missing ref (ls-remote exit 2) fails"
assert_file_equals "" "$SETTLE_STDOUT" "missing ref emits no SHA"

for MALFORMED in \
	"" \
	"$(printf 'shortsha\trefs/heads/main\n')" \
	"$(printf 'zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz\trefs/heads/main\n')" \
	"$(printf '%s\trefs/heads/main-backup\n' "$SHA_A")" \
	"$(printf '%s refs/heads/main\n' "$SHA_A")" \
	"$(printf '%s\trefs/heads/main\n%s\trefs/heads/main\n' "$SHA_A" "$SHA_B")"; do
	run_settle_unit "0" 0 0 "$MALFORMED"
	assert_equals "1" "$SETTLE_STATUS" "malformed ls-remote output fails"
	assert_file_equals "" "$SETTLE_STDOUT" "malformed output emits no SHA"
done

start_test "settle_before_sync CLI reads refs/heads/main from a real local origin fixture"
SETTLE_CLONE="$FIXTURE_WORK/settle-cli-clone"
git clone -q "$FIXTURE_GITEA/schoen/MFTLib.git" "$SETTLE_CLONE"
EXPECTED_MAIN_TIP="$(git --git-dir="$FIXTURE_GITEA/schoen/MFTLib.git" rev-parse refs/heads/main)"
CLI_SHA="$(cd "$SETTLE_CLONE" && MFTLIB_SYNC_SETTLE_SECONDS=0 bash "$SETTLE_SCRIPT_PATH" 2>"$SETTLE_STDERR")"
CLI_STATUS=$?
assert_equals "0" "$CLI_STATUS" "CLI exits successfully against local bare origin"
assert_equals "$EXPECTED_MAIN_TIP" "$CLI_SHA" "CLI emits exact refs/heads/main tip"
assert_file_contains "$SETTLE_STDERR" "selected refs/heads/main at $EXPECTED_MAIN_TIP" "CLI logs selection to stderr"

# --- batching decision replay at the script seam ----------------------------
# Mirror the workflow's paths filter and push/dispatch gating at the
# script boundary to verify the historical A -> R reproduction and burst cases
# without wall-clock sleeps. (Actual Gitea concurrency cancellation and needs
# evaluation are verified separately against Gitea v28.4.0.)

push_qualifies_for_sync() {
	# push_qualifies_for_sync <comma_separated_paths>: returns 0 if at least one
	# changed path is a consumer input, which is what sync-consumers.yml's
	# `paths:` filter admits (a directory entry matches everything below it).
	local paths="$1" path entry
	local IFS=','
	for path in $paths; do
		while IFS= read -r entry; do
			case "$entry" in
			*/) [[ "$path" == "$entry"* ]] && return 0 ;;
			*) [ "$path" = "$entry" ] && return 0 ;;
			esac
		done < <(consumer_inputs_pathspecs)
	done
	return 1
}

replay_push_batch() {
	# replay_push_batch <mode> <events...>:
	# mode: event_sha (old), naive_skip (skip if tip != event_sha), settled_main (new).
	# Each push is "push|sha|paths".
	# Prints "FANOUT <sha>" for each fan-out invocation.
	local mode="$1"
	shift
	local current_tip="" pending_sha="" event sha paths selected
	for event in "$@"; do
		IFS='|' read -r _ sha paths <<<"$event"
		current_tip="$sha"
		if push_qualifies_for_sync "$paths"; then
			if [ "$mode" = "event_sha" ]; then
				printf 'FANOUT %s\n' "$sha"
			else
				# Newer qualifying push cancels older pending settle wait.
				pending_sha="$sha"
			fi
		fi
	done
	if [ -n "$pending_sha" ]; then
		if [ "$mode" = "naive_skip" ]; then
			if [ "$current_tip" = "$pending_sha" ]; then
				printf 'FANOUT %s\n' "$pending_sha"
			fi
		elif [ "$mode" = "settled_main" ]; then
			run_settle_unit "0" 0 0 "$current_tip"$'\trefs/heads/main'
			read_capture selected "$SETTLE_STDOUT" || return
			if [ "$SETTLE_STATUS" -eq 0 ] && [ -n "$selected" ]; then
				printf 'FANOUT %s\n' "$selected"
			fi
		fi
	fi
}

start_test "historical A -> R (TEST-REPORT.md) reproduction: old pins A, naive drops, fixed pins R once"
OLD_OUT="$(replay_push_batch event_sha "push|$SHA_A|MFTLib/Index.cs" "push|$SHA_R|TEST-REPORT.md")"
NAIVE_OUT="$(replay_push_batch naive_skip "push|$SHA_A|MFTLib/Index.cs" "push|$SHA_R|TEST-REPORT.md")"
FIXED_OUT="$(replay_push_batch settled_main "push|$SHA_A|MFTLib/Index.cs" "push|$SHA_R|TEST-REPORT.md")"
assert_equals "FANOUT $SHA_A" "$OLD_OUT" "legacy event-SHA flow pinned stale A"
assert_equals "" "$NAIVE_OUT" "naive tip!=event_sha skip dropped the batch (zero fan-outs)"
assert_equals "FANOUT $SHA_R" "$FIXED_OUT" "fixed settle publishes once with full SHA R"

start_test "trailing ignored paths (tests, scripts, CI, docs, benchmarks) are absorbed into a pending batch"
for IGNORED_PATH in "TEST-REPORT.md" "docs/quality-gates.md" "Benchmark/baselines/2026-12-06.txt" "MFTLib.Tests/IndexTests.cs" "scripts/run-tests.ps1" ".gitea/workflows/test.yml"; do
	FIXED_OUT="$(replay_push_batch settled_main "push|$SHA_A|MFTLib/Index.cs" "push|$SHA_R|$IGNORED_PATH")"
	assert_equals "FANOUT $SHA_R" "$FIXED_OUT" "A -> ignored ($IGNORED_PATH) publishes once at R"
	ALONE_OUT="$(replay_push_batch settled_main "push|$SHA_R|$IGNORED_PATH")"
	assert_equals "" "$ALONE_OUT" "ignored-only push ($IGNORED_PATH) alone starts zero fan-outs"
done

start_test "qualifying bursts, mixed pushes, and unchanged tip behave as specified"
assert_equals "FANOUT $SHA_C" \
	"$(replay_push_batch settled_main "push|$SHA_A|MFTLib/A.cs" "push|$SHA_B|MFTLib/B.cs" "push|$SHA_C|MFTLib/C.cs")" \
	"A -> B -> C qualifying burst publishes once at C"
assert_equals "FANOUT $SHA_R" \
	"$(replay_push_batch settled_main "push|$SHA_A|MFTLib/A.cs" "push|$SHA_B|MFTLib/B.cs" "push|$SHA_R|TEST-REPORT.md")" \
	"A -> B -> R publishes once at R"
assert_equals "FANOUT $SHA_A" \
	"$(replay_push_batch settled_main "push|$SHA_A|MFTLib/A.cs")" \
	"unchanged tip publishes once at A"
assert_equals "FANOUT $SHA_A" \
	"$(replay_push_batch settled_main "push|$SHA_A|docs/guide.md,MFTLib/Code.cs")" \
	"mixed ignored+code push remains qualifying"

start_test "historical A -> R end-to-end against local consumer bare repositories pins R once per consumer"
HIST_A="$(append_mftlib_commit hist-qualifying-A)"
HIST_R="$(append_mftlib_commit hist-report-R TEST-REPORT.md)"
FIXTURE_REPOS="consumer-batch-a consumer-batch-b"
make_consumer consumer-batch-a "$OLD_SHA" "../MFTLib.git"
make_consumer consumer-batch-b "$OLD_SHA" "../MFTLib.git"
HIST_SELECTED="$(
	settle_sleep() { :; }
	settle_read_main_tip() {
		git ls-remote --exit-code "$FIXTURE_GITEA/schoen/MFTLib.git" refs/heads/main
	}
	MFTLIB_SYNC_SETTLE_SECONDS=900 settle_before_sync 2>/dev/null
)"
assert_equals "$HIST_R" "$HIST_SELECTED" "settle selects trailing report commit R over earlier A ($HIST_A)"
run_sync "$HIST_SELECTED"
assert_equals "0" "$RUN_STATUS" "fan-out succeeds for selected R"
assert_equals "$HIST_R" "$(gitlink_of consumer-batch-a "$BRANCH")" "consumer-batch-a gitlink updated to R"
assert_equals "$HIST_R" "$(gitlink_of consumer-batch-b "$BRANCH")" "consumer-batch-b gitlink updated to R"
assert_equals "2" "$(wc -l <"$PR_LOG" | tr -d ' ')" "exactly one PR created per consumer fixture"

start_test "a queued first-attempt writer cannot undo a newer main dispatch's pins"
SETTLED_PIN="$(append_mftlib_commit dispatch-first-qualifying)"
DISPATCH_PIN="$(append_mftlib_commit dispatch-first-report TEST-REPORT.md)"
FIXTURE_REPOS="consumer-batch-a consumer-batch-b"
run_sync "$DISPATCH_PIN"
assert_equals "0" "$RUN_STATUS" "the admitted dispatch publishes R after the push settled at A"
OPEN_BUMP_TIP="$(bump_tip_of consumer-batch-a)"
# The second consumer's bump merges while the older writer is waiting.
MERGED_BUMP_TIP="$(bump_tip_of consumer-batch-b)"
git --git-dir="$FIXTURE_GITEA/schoen/consumer-batch-b.git" update-ref refs/heads/main "$MERGED_BUMP_TIP"
git --git-dir="$FIXTURE_GITEA/schoen/consumer-batch-b.git" update-ref -d "refs/heads/$BRANCH"
rm "$FIXTURE_ROOT/consumer-batch-b.open"
make_consumer consumer-batch-lagging "$OLD_SHA" "../MFTLib.git"
FIXTURE_REPOS+=" consumer-batch-lagging"
run_sync "$SETTLED_PIN"
assert_equals "0" "$RUN_STATUS" "the older writer succeeds"
assert_equals "$DISPATCH_PIN" "$(gitlink_of consumer-batch-a "$BRANCH")" "the open bump still pins R"
assert_equals "$OPEN_BUMP_TIP" "$(bump_tip_of consumer-batch-a)" "the open bump ref was not touched"
assert_equals "$DISPATCH_PIN" "$(gitlink_of consumer-batch-b main)" "the default branch still pins R"
assert_equals "" "$(bump_branch_refs_of consumer-batch-b)" "no rollback PR branch is created after a merge"
assert_file_contains "$RUN_STDOUT" "include a newer main commit" "the writer reports why it skipped newer pins"
assert_equals "$SETTLED_PIN" "$(gitlink_of consumer-batch-lagging "$BRANCH")" "a lagging consumer still gets the window-close SHA A"
assert_file_equals "consumer-batch-lagging|main|$BRANCH|external/MFTLib|rebuild" "$PR_LOG" "only the lagging consumer gets a PR write"

# --- consumer inputs: skip commits no consumer builds -------------------------

start_test "a consumer is not bumped for a commit that changes no consumer input, and the next real change carries it"
INPUT_PIN="$(append_mftlib_commit input-pin)"
TESTS_ONLY="$(append_mftlib_commit tests-only MFTLib.Tests/Only.cs)"
SCRIPTS_ONLY="$(append_mftlib_commit scripts-only scripts/only.sh)"
FIXTURE_REPOS="consumer-scope"
make_consumer consumer-scope "$INPUT_PIN" "../MFTLib.git"
EVENT_NAME=workflow_dispatch run_sync "$SCRIPTS_ONLY"
assert_equals "0" "$RUN_STATUS" "a tests and scripts only range exits successfully"
assert_equals "" "$(bump_branch_refs_of consumer-scope)" "no bump branch is created"
assert_equals "0" "$(wc -l <"$PR_LOG" | tr -d ' ')" "no pull request is opened"
assert_file_contains "$RUN_STDOUT" "only outside the consumer inputs" "the summary names why it skipped"
assert_equals "$INPUT_PIN" "$(gitlink_of consumer-scope main)" "the default branch pin is untouched"
REAL_CHANGE="$(append_mftlib_commit real-change MFTLibNative/real.cpp)"
TRAILING_DOCS="$(append_mftlib_commit trailing-docs docs/trailing.md)"
run_sync "$TRAILING_DOCS"
assert_equals "$TRAILING_DOCS" "$(gitlink_of consumer-scope "$BRANCH")" "the next bump pins main's tip and carries the skipped commits ($REAL_CHANGE included)"
assert_equals "1" "$(wc -l <"$PR_LOG" | tr -d ' ')" "one pull request carries the real change"

start_test "an open bump that already covers every consumer input is left alone"
run_sync "$(append_mftlib_commit tests-after-open-bump MFTLib.Tests/After.cs)"
assert_equals "$TRAILING_DOCS" "$(gitlink_of consumer-scope "$BRANCH")" "the open bump keeps its pin"
assert_equals "0" "$(wc -l <"$PR_LOG" | tr -d ' ')" "no pull request write"

start_test "an upstream revert still updates an open bump even when default and main match"
REVERT_A="$(append_mftlib_commit revert-base)"
REVERT_B="$(append_mftlib_commit revert-input MFTLib/RevertMe.cs)"
(
	cd "$FIXTURE_WORK/mftlib-work" || exit 1
	git revert --no-edit "$REVERT_B" >/dev/null 2>&1
	git push -q origin HEAD:refs/heads/main
)
REVERT_C="$(git -C "$FIXTURE_WORK/mftlib-work" rev-parse HEAD)"
FIXTURE_REPOS="consumer-revert"
make_consumer consumer-revert "$REVERT_A" "../MFTLib.git"
run_sync "$REVERT_B"
assert_equals "0" "$RUN_STATUS" "the initial bump to B succeeds"
assert_equals "$REVERT_B" "$(gitlink_of consumer-revert "$BRANCH")" "open bump pins B"
run_sync "$REVERT_C"
assert_equals "0" "$RUN_STATUS" "sync after reverting B to C succeeds"
assert_equals "$REVERT_C" "$(gitlink_of consumer-revert "$BRANCH")" "open bump moves from B to C even though A and C have identical consumer inputs"
assert_equals "1" "$(wc -l <"$PR_LOG" | tr -d ' ')" "the open pull request is updated for C"

start_test "each consumer input path is detected on its own and ignored paths are not"
SCOPE_WORK="$FIXTURE_WORK/scope-work"
git clone -q "$FIXTURE_GITEA/schoen/MFTLib.git" "$SCOPE_WORK"
git -C "$SCOPE_WORK" config user.name fixture
git -C "$SCOPE_WORK" config user.email fixture@example.invalid
SCOPE_BASE="$(git -C "$SCOPE_WORK" rev-parse HEAD)"
SCOPE_GIT_DIRECTORY="$SCOPE_WORK/.git"
for INPUT_PATH in MFTLib/Index.cs MFTLibNative/core/x.cpp MFTLibTestExtensions/Harness.cs MFTLib.Tests/BannedSymbols.txt MFTLib.sln MFTLibNative.Linux.props Directory.Build.props Directory.Build.targets .editorconfig; do
	mkdir -p "$SCOPE_WORK/$(dirname "$INPUT_PATH")"
	printf '%s\n' "scope-$INPUT_PATH" >>"$SCOPE_WORK/$INPUT_PATH"
	git -C "$SCOPE_WORK" add "$INPUT_PATH"
	git -C "$SCOPE_WORK" commit -qm "change: scope-$INPUT_PATH"
	SCOPE_CHANGE="$(git -C "$SCOPE_WORK" rev-parse HEAD)"
	consumer_inputs_changed "$SCOPE_GIT_DIRECTORY" "$SCOPE_BASE" "$SCOPE_CHANGE"
	assert_equals "0" "$?" "$INPUT_PATH is a consumer input"
	SCOPE_BASE="$SCOPE_CHANGE"
done
for IGNORED_PATH in MFTLib.Tests/Other.cs scripts/other.sh .gitea/workflows/other.yml Benchmark/other.cs SampleProgram.Direct/other.cs VolumeAccuracy/other.cs .aislop/other.yml README.md TEST-REPORT.md; do
	mkdir -p "$SCOPE_WORK/$(dirname "$IGNORED_PATH")"
	printf '%s\n' "scope-$IGNORED_PATH" >>"$SCOPE_WORK/$IGNORED_PATH"
	git -C "$SCOPE_WORK" add "$IGNORED_PATH"
	git -C "$SCOPE_WORK" commit -qm "change: scope-$IGNORED_PATH"
	SCOPE_CHANGE="$(git -C "$SCOPE_WORK" rev-parse HEAD)"
	consumer_inputs_changed "$SCOPE_GIT_DIRECTORY" "$SCOPE_BASE" "$SCOPE_CHANGE"
	assert_equals "1" "$?" "$IGNORED_PATH is not a consumer input"
	SCOPE_BASE="$SCOPE_CHANGE"
done
consumer_inputs_changed "$SCOPE_GIT_DIRECTORY" "$SCOPE_BASE" 0000000000000000000000000000000000000000
assert_equals "2" "$?" "an unknown commit is reported as an error, not as unchanged"

WORKFLOW_TEXT="$(tr -d '\r' <"$SCRIPT_DIRECTORY/../.gitea/workflows/sync-consumers.yml")"
start_test "the workflow push paths repeat scripts/consumer_inputs.txt exactly"
EXPECTED_PATHS="$(consumer_inputs_pathspecs | sed 's|/$|/**|')"
WORKFLOW_PATHS="$(printf '%s\n' "$WORKFLOW_TEXT" | awk '/^    paths:/{in_paths=1; next} in_paths && /^      - /{print; next} in_paths{exit}' | sed "s/^      - '//; s/'\$//")"
assert_equals "$EXPECTED_PATHS" "$WORKFLOW_PATHS" "the trigger paths and the consumer input list agree"

# --- workflow trigger and job wiring ----------------------------------------

# The fan-out must run on every qualifying main push (one that touches a
# consumer input) as well as on manual dispatch. Fixed spelling of the whole
# on: block, so a dispatch-only workflow fails here instead of silently never
# bumping.
start_test "sync workflow runs on main pushes and on dispatch with split settle/fan-out concurrency"
EXPECTED_TRIGGER="on:
  push:
    branches: [main]
    paths:
$(consumer_inputs_pathspecs | sed "s|/\$|/**|; s|.*|      - '&'|")
  workflow_dispatch:"
WORKFLOW_TEXT="$(tr -d '\r' <"$SCRIPT_DIRECTORY/../.gitea/workflows/sync-consumers.yml")"
WORKFLOW_EXECUTABLE="$(printf '%s\n' "$WORKFLOW_TEXT" | grep -v '^[[:space:]]*#')"
EXPECTED_SETTLE_CONCURRENCY='    concurrency:
      group: sync-consumers-settle-${{ github.event_name == '\''push'\'' && github.ref || github.run_id }}
      cancel-in-progress: true'
EXPECTED_FAN_OUT_CONCURRENCY='    concurrency:
      group: sync-consumers-fan-out-${{ github.ref }}
      cancel-in-progress: false'
assert_contains "$WORKFLOW_EXECUTABLE" "$EXPECTED_TRIGGER" "workflow declares the push trigger with its path filter"
assert_not_contains "$WORKFLOW_EXECUTABLE" "$(printf '\nconcurrency:\n')" "no workflow-level concurrency group"
assert_contains "$WORKFLOW_EXECUTABLE" "$EXPECTED_SETTLE_CONCURRENCY" "push waits cancel each other but dispatch is isolated"
assert_contains "$WORKFLOW_EXECUTABLE" "$EXPECTED_FAN_OUT_CONCURRENCY" "fan-out job owns the ref-scoped serialized write concurrency group and never cancels an active writer"
assert_contains "$WORKFLOW_EXECUTABLE" '          SYNC_REF: ${{ github.ref }}
        run: |
          set -euo pipefail
          if [ "$SYNC_REF" = refs/heads/main ]; then
            printf '\''eligible=true\n'\'' >> "$GITHUB_OUTPUT"' "only exact main emits writer eligibility"
assert_contains "$WORKFLOW_EXECUTABLE" '      eligible: ${{ steps.eligibility.outputs.eligible }}' "settle exports the exact-ref decision"
assert_contains "$WORKFLOW_EXECUTABLE" "      needs.settle.outputs.eligible == 'true' &&" "ineligible dispatch cannot join writer concurrency"
assert_contains "$WORKFLOW_EXECUTABLE" "        if: steps.eligibility.outputs.eligible == 'true' && github.event_name == 'push'" "only a qualifying push waits"
assert_contains "$WORKFLOW_EXECUTABLE" "    needs: settle
    if: >-
      needs.settle.result == 'success' &&" "writer requires the read-only job to succeed"
assert_contains "$WORKFLOW_EXECUTABLE" "(github.event_name == 'push' && needs.settle.outputs.sha != '')" "push fan-out requires a non-empty settle output"
assert_contains "$WORKFLOW_EXECUTABLE" '          EVENT_NAME: ${{ github.event_name }}
          RUN_ATTEMPT: ${{ github.run_attempt }}
          SETTLED_SHA: ${{ needs.settle.outputs.sha }}
        run: |
          set -euo pipefail
          selected_sha="$SETTLED_SHA"
          if [ "$EVENT_NAME" = workflow_dispatch ] || [ "$RUN_ATTEMPT" != 1 ]; then
            selected_sha="$(MFTLIB_SYNC_SETTLE_SECONDS=0 bash scripts/settle_before_sync.sh)"' "manual and retry writers read the current tip without waiting"
assert_contains "$WORKFLOW_EXECUTABLE" '      - name: Sync consumer repos to the new MFTLib pin
        env:
          EVENT_NAME: ${{ github.event_name }}
          RUN_ATTEMPT: ${{ github.run_attempt }}
          GITEA_TOKEN: ${{ secrets.MFTLIB_SYNC_TOKEN }}
          GITEA_URL: ${{ github.server_url }}
          PIN_SHA: ${{ steps.pin.outputs.sha }}
        run: |
          bash scripts/sync_consumers.sh "$PIN_SHA"' "sync receives the admitted pin and writer context"
assert_equals "1" "$(printf '%s\n' "$WORKFLOW_TEXT" | grep -v '^[[:space:]]*#' | grep -c 'MFTLIB_SYNC_TOKEN')" "MFTLIB_SYNC_TOKEN stays confined to the single write step"

# --- report -----------------------------------------------------------------

printf '\n%s\n' "sync_consumers.tests.sh: $TESTS_RUN tests, $FAILURES assertion failures"
if [ "$FAILURES" -ne 0 ]; then
	exit 1
fi
exit 0
