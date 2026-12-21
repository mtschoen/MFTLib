#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2153,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Gitea transport doubles and the helpers that run main against them.
# Sourced by scripts/sync_consumers.tests.sh.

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
	# run_sync_listing <names> [flags...] <new_sha>: run main in a subshell
	# against a list file naming exactly <names>, capturing streams and status.
	local names="$1"
	shift
	: >"$PR_LOG"
	: >"$UPDATE_PR_LOG"
	: >"$FINALIZE_LOG"
	write_expected_list "$FIXTURE_ROOT/expected_consumers.txt" "$names"
	( EXPECTED_CONSUMERS_FILE="$FIXTURE_ROOT/expected_consumers.txt" main "$@" ) >"$RUN_STDOUT" 2>"$RUN_STDERR"
	RUN_STATUS=$?
}

run_sync() {
	# run_sync [flags...] <new_sha>: run_sync_listing with the consumer fixtures as the list.
	run_sync_listing "$(default_expected_names)" "$@"
}

bump_branch_refs_of() {
	# bump_branch_refs_of <name>: echo any pin-bump branch the fixture holds.
	git --git-dir="$FIXTURE_GITEA/schoen/$1.git" for-each-ref --format='%(refname)' "refs/heads/$BRANCH"
}
