#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2153,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Hourly batching at the script seam, and consumer-input skipping.
# Sourced by scripts/sync_consumers.tests.sh.

# --- hourly batching at the script seam -------------------------------------
# Each scheduled or dispatched run passes main's tip, read after the run is
# admitted to the serialized write group, so merges between two ticks land in
# one bump. A dry run decides whether a tick writes at all.

run_dry_sync() {
	# run_dry_sync [flags...] <new_sha>: main --dry-run against the consumer
	# fixtures, with every write seam's log cleared so a test can assert that
	# none was used.
	: >"$PR_LOG"
	: >"$UPDATE_PR_LOG"
	: >"$FINALIZE_LOG"
	write_expected_list "$FIXTURE_ROOT/expected_consumers.txt" "$(default_expected_names)"
	( EXPECTED_CONSUMERS_FILE="$FIXTURE_ROOT/expected_consumers.txt" main --dry-run "$@" ) >"$RUN_STDOUT" 2>"$RUN_STDERR"
	RUN_STATUS=$?
}

fixture_main_tip() {
	git --git-dir="$FIXTURE_GITEA/schoen/MFTLib.git" rev-parse refs/heads/main
}

start_test "a tick after a qualifying commit A and a trailing report commit R pins R once per consumer"
HIST_A="$(append_mftlib_commit hist-qualifying-A)"
HIST_R="$(append_mftlib_commit hist-report-R TEST-REPORT.md)"
FIXTURE_REPOS="consumer-batch-a consumer-batch-b"
make_consumer consumer-batch-a "$OLD_SHA" "../MFTLib.git"
make_consumer consumer-batch-b "$OLD_SHA" "../MFTLib.git"
TICK_TIP="$(fixture_main_tip)"
assert_equals "$HIST_R" "$TICK_TIP" "the tick reads the trailing report commit R as main's tip, not A ($HIST_A)"
run_sync "$TICK_TIP"
assert_equals "0" "$RUN_STATUS" "fan-out succeeds for the tip R"
assert_equals "$HIST_R" "$(gitlink_of consumer-batch-a "$BRANCH")" "consumer-batch-a gitlink updated to R"
assert_equals "$HIST_R" "$(gitlink_of consumer-batch-b "$BRANCH")" "consumer-batch-b gitlink updated to R"
assert_equals "2" "$(wc -l <"$PR_LOG" | tr -d ' ')" "exactly one PR created per consumer fixture"

start_test "a queued older writer cannot undo a newer run's pins"
OLDER_PIN="$(append_mftlib_commit queued-first-qualifying)"
NEWER_PIN="$(append_mftlib_commit queued-first-report TEST-REPORT.md)"
FIXTURE_REPOS="consumer-batch-a consumer-batch-b"
run_sync "$NEWER_PIN"
assert_equals "0" "$RUN_STATUS" "the newer run publishes R"
OPEN_BUMP_TIP="$(bump_tip_of consumer-batch-a)"
# The second consumer's bump merges while the older writer is queued.
MERGED_BUMP_TIP="$(bump_tip_of consumer-batch-b)"
git --git-dir="$FIXTURE_GITEA/schoen/consumer-batch-b.git" update-ref refs/heads/main "$MERGED_BUMP_TIP"
git --git-dir="$FIXTURE_GITEA/schoen/consumer-batch-b.git" update-ref -d "refs/heads/$BRANCH"
rm "$FIXTURE_ROOT/consumer-batch-b.open"
make_consumer consumer-batch-lagging "$OLD_SHA" "../MFTLib.git"
FIXTURE_REPOS+=" consumer-batch-lagging"
run_sync "$OLDER_PIN"
assert_equals "0" "$RUN_STATUS" "the older writer succeeds"
assert_equals "$NEWER_PIN" "$(gitlink_of consumer-batch-a "$BRANCH")" "the open bump still pins R"
assert_equals "$OPEN_BUMP_TIP" "$(bump_tip_of consumer-batch-a)" "the open bump ref was not touched"
assert_equals "$NEWER_PIN" "$(gitlink_of consumer-batch-b main)" "the default branch still pins R"
assert_equals "" "$(bump_branch_refs_of consumer-batch-b)" "no rollback PR branch is created after a merge"
assert_file_contains "$RUN_STDOUT" "include a newer main commit" "the writer reports why it skipped newer pins"
assert_equals "$OLDER_PIN" "$(gitlink_of consumer-batch-lagging "$BRANCH")" "a lagging consumer still gets the older writer's pin"
assert_file_equals "consumer-batch-lagging|main|$BRANCH|external/MFTLib|rebuild" "$PR_LOG" "only the lagging consumer gets a PR write"

start_test "dry run: every pin already equals main's tip, so the tick writes nothing"
DRY_TIP="$(append_mftlib_commit dry-tip)"
FIXTURE_REPOS="consumer-dry-current"
make_consumer consumer-dry-current "$DRY_TIP" "../MFTLib.git"
run_dry_sync "$DRY_TIP"
assert_equals "0" "$RUN_STATUS" "dry run exits 0 when nothing would be written"
assert_file_contains "$RUN_STDOUT" "already pinned to ${DRY_TIP:0:12}" "the summary names the current pin"
assert_file_contains "$RUN_STDOUT" "dry run: nothing to write" "the dry run says it would write nothing"
assert_equals "" "$(bump_branch_refs_of consumer-dry-current)" "no bump branch is created"
assert_file_equals "" "$PR_LOG" "no pull request is opened"

start_test "dry run: a pin that differs only outside the consumer inputs writes nothing"
DRY_OUTSIDE="$(append_mftlib_commit dry-tests-only MFTLib.Tests/DryOnly.cs)"
run_dry_sync "$DRY_OUTSIDE"
assert_equals "0" "$RUN_STATUS" "dry run exits 0 for a tests-only range"
assert_file_contains "$RUN_STDOUT" "only outside the consumer inputs" "the summary names why nothing would be written"
assert_equals "" "$(bump_branch_refs_of consumer-dry-current)" "no bump branch is created"

start_test "dry run: a consumer input change reports a bump and writes nothing; the real run then bumps"
DRY_INPUT="$(append_mftlib_commit dry-input MFTLib/DryInput.cs)"
run_dry_sync "$DRY_INPUT"
assert_equals "3" "$RUN_STATUS" "dry run exits 3 when a real run would write"
assert_file_contains "$RUN_STDOUT" "would bump" "the summary names the bump a real run would make"
assert_file_contains "$RUN_STDOUT" "would write to 1 consumer(s)" "the dry run counts the consumers a real run would write"
assert_equals "" "$(bump_branch_refs_of consumer-dry-current)" "the dry run pushes no bump branch"
assert_file_equals "" "$PR_LOG" "the dry run opens no pull request"
assert_file_equals "" "$FINALIZE_LOG" "the dry run requests no label or auto-merge"
run_sync "$DRY_INPUT"
assert_equals "0" "$RUN_STATUS" "the real run that follows succeeds"
assert_equals "$DRY_INPUT" "$(gitlink_of consumer-dry-current "$BRANCH")" "the real run pins the tip the dry run saw"
assert_equals "1" "$(wc -l <"$PR_LOG" | tr -d ' ')" "the real run opens one pull request"

start_test "dry run: an open bump that already pins the tip reports a refresh and writes nothing"
DRY_BUMP_TIP="$(bump_tip_of consumer-dry-current)"
run_dry_sync "$DRY_INPUT"
assert_equals "3" "$RUN_STATUS" "dry run exits 3 when a real run would refresh the open pull request"
assert_file_contains "$RUN_STDOUT" "would refresh" "the summary names the refresh"
assert_file_equals "" "$UPDATE_PR_LOG" "the dry run patches no pull request"
assert_file_equals "" "$FINALIZE_LOG" "the dry run requests no label or auto-merge"
assert_equals "$DRY_BUMP_TIP" "$(bump_tip_of consumer-dry-current)" "the open bump ref was not touched"

start_test "an open bump that already pins the tip stays idle in the scheduled probe and writer"
run_dry_sync --skip-unchanged-open-bumps "$DRY_INPUT"
assert_equals "0" "$RUN_STATUS" "scheduled dry run exits 0 when the open bump already pins the tip"
assert_file_contains "$RUN_STDOUT" "open $BRANCH already pins ${DRY_INPUT:0:12}" "the summary names the current open bump"
assert_file_contains "$RUN_STDOUT" "dry run: nothing to write" "the scheduled dry run says it would write nothing"
assert_file_equals "" "$UPDATE_PR_LOG" "the scheduled dry run patches no pull request"
assert_file_equals "" "$FINALIZE_LOG" "the scheduled dry run requests no label or auto-merge"
run_sync --skip-unchanged-open-bumps "$DRY_INPUT"
assert_equals "0" "$RUN_STATUS" "scheduled writer exits 0 without refreshing an already-current open bump"
assert_file_contains "$RUN_STDOUT" "open $BRANCH already pins ${DRY_INPUT:0:12}" "the scheduled writer records the skip"
assert_file_equals "" "$UPDATE_PR_LOG" "the scheduled writer patches no pull request"
assert_file_equals "" "$FINALIZE_LOG" "the scheduled writer requests no label or auto-merge"
assert_equals "$DRY_BUMP_TIP" "$(bump_tip_of consumer-dry-current)" "the open bump ref was not touched"

start_test "dry run: an expected-consumers mismatch fails as a real run does"
FIXTURE_REPOS="consumer-dry-current"
write_expected_list "$FIXTURE_ROOT/expected_consumers.txt" "consumer-dry-current ghost-dry"
( EXPECTED_CONSUMERS_FILE="$FIXTURE_ROOT/expected_consumers.txt" main --dry-run "$DRY_INPUT" ) >"$RUN_STDOUT" 2>"$RUN_STDERR"
assert_equals "1" "$?" "dry run exits 1 on a list mismatch, never 0 or 3"

# --- consumer inputs: skip commits no consumer builds -------------------------

start_test "a consumer is not bumped for a commit that changes no consumer input, and the next real change carries it"
INPUT_PIN="$(append_mftlib_commit input-pin)"
append_mftlib_commit tests-only MFTLib.Tests/Only.cs >/dev/null
SCRIPTS_ONLY="$(append_mftlib_commit scripts-only scripts/only.sh)"
FIXTURE_REPOS="consumer-scope"
make_consumer consumer-scope "$INPUT_PIN" "../MFTLib.git"
run_sync "$SCRIPTS_ONLY"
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

start_test "scheduled runs leave an open bump alone when it already covers every consumer input"
EQUIVALENT_TIP="$(append_mftlib_commit tests-after-open-bump MFTLib.Tests/After.cs)"
run_dry_sync --skip-unchanged-open-bumps "$EQUIVALENT_TIP"
assert_equals "0" "$RUN_STATUS" "the scheduled probe sees no work for an input-equivalent open bump"
run_sync --skip-unchanged-open-bumps "$EQUIVALENT_TIP"
assert_equals "0" "$RUN_STATUS" "the scheduled writer exits successfully"
assert_equals "$TRAILING_DOCS" "$(gitlink_of consumer-scope "$BRANCH")" "the open bump keeps its pin"
assert_equals "0" "$(wc -l <"$PR_LOG" | tr -d ' ')" "no pull request write"

start_test "a revert on main still updates an open bump even when default branch matches main's consumer inputs"
REVERT_A="$(append_mftlib_commit revert-base-A MFTLib/RevertTarget.cs)"
REVERT_B="$(append_mftlib_commit revert-change-B MFTLib/RevertTarget.cs)"
FIXTURE_REPOS="consumer-revert"
make_consumer consumer-revert "$REVERT_A" "../MFTLib.git"
run_sync "$REVERT_B"
assert_equals "0" "$RUN_STATUS" "initial bump to B succeeds"
assert_equals "$REVERT_B" "$(gitlink_of consumer-revert "$BRANCH")" "open bump pins B"
REVERT_C="$(
	cd "$FIXTURE_WORK/mftlib-work" || exit 1
	git revert --no-edit "$REVERT_B" >/dev/null
	git push -q origin HEAD:refs/heads/main
	git rev-parse HEAD
)"
run_dry_sync --skip-unchanged-open-bumps "$REVERT_C"
assert_equals "3" "$RUN_STATUS" "scheduled dry run exits 3 instead of short-circuiting on default-branch input equality"
assert_file_contains "$RUN_STDOUT" "would bump" "dry run reports the open bump must move to C"
run_sync --skip-unchanged-open-bumps "$REVERT_C"
assert_equals "0" "$RUN_STATUS" "real run updates the open bump to C"
assert_equals "$REVERT_C" "$(gitlink_of consumer-revert "$BRANCH")" "open bump now pins C instead of reverted B"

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
