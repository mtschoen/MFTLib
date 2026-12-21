#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2153,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Rebuild versus append of an existing bump branch.
# Sourced by scripts/sync_consumers.tests.sh.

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

start_test "manual dispatch can recover a failed rebuild PATCH after a docs-only main advance"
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
run_sync --dry-run "$RETRY_SHA"
assert_equals "3" "$RUN_STATUS" "the dispatch probe detects recovery work"
assert_file_contains "$RUN_STDOUT" "would bump" "the probe reports that the open bump needs to advance"
assert_equals "$NEWER_SHA" "$(gitlink_of consumer-refresh-retry "$BRANCH")" "the probe does not change the bump pin"
assert_file_equals "" "$UPDATE_PR_LOG" "the probe does not PATCH"
assert_file_equals "" "$FINALIZE_LOG" "the probe does not finalize"
FIXTURE_CREATE_CONFLICT=true UPDATE_PR_EXIT=0 run_sync "$RETRY_SHA"
assert_equals "0" "$RUN_STATUS" "manual recovery succeeds"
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
UPDATE_PR_EXIT=0 run_sync "$OBSERVED_PIN"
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
