#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2153,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Bot identity, and full main runs against fixture repositories, including list reading.
# Sourced by scripts/sync_consumers.tests.sh.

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
run_sync_listing "consumer-a2" --dry-run --skip-unchanged-open-bumps "$NEW_SHA"
assert_equals "3" "$RUN_STATUS" "the scheduled probe requests the writer despite the failed peer"
assert_file_contains "$RUN_STDOUT" "would bump" "plans the healthy bump"
assert_file_contains "$RUN_STDOUT" "is not a readable gitlink" "reports the failed peer in the probe"
assert_equals "" "$(bump_branch_refs_of consumer-a2)" "the probe does not push"
assert_file_equals "" "$PR_LOG" "the probe does not open a pull request"
run_sync_listing "consumer-a2" "$NEW_SHA"
assert_equals "1" "$RUN_STATUS" "exits non-zero"
assert_file_contains "$RUN_STDOUT" "consumer-broken" "reports the broken repo"
assert_file_contains "$RUN_STDOUT" "is not a readable gitlink" "explains the failure"
assert_file_not_contains "$RUN_STDERR" "consumer-broken pins MFTLib" "does not report an unlisted consumer"
assert_file_not_contains "$RUN_STDERR" "expected consumer consumer-broken" "does not report a missing consumer"
assert_equals "$NEW_SHA" "$(gitlink_of consumer-a2 "$BRANCH")" "still bumps the healthy consumer"
run_sync_listing "consumer-a2" --dry-run --skip-unchanged-open-bumps "$NEW_SHA"
assert_equals "1" "$RUN_STATUS" "a failed peer still fails the probe when no writes are planned"
