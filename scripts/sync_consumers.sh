#!/usr/bin/env bash
# Fan out an MFTLib pin bump to every consumer repository on the
# configured Gitea instance. Invoked by .gitea/workflows/sync-consumers.yml on
# its hourly schedule and on manual dispatch, with main's tip.
#
# Required one-time setup (not performed by this script): create an Actions
# secret named MFTLIB_SYNC_TOKEN on this repository holding a Gitea personal
# access token for the claude-code bot, scoped at least write:repository and
# read:repository. claude-code must also be a write collaborator on every
# consumer repository this script updates, or repos/search will not surface
# private ones and the push/PR-create calls below will 403.
#
# Convention: a consumer repository pins MFTLib with a git submodule whose url
# resolves to this repository. file-wizard and git-wizard declare that submodule at
# external/MFTLib with the relative url ../MFTLib.git (schoen-lab at
# satellites/mftlib); the path is read from
# .gitmodules rather than assumed. The gitlink is the single source of truth
# for the pin, so the bump commits the new sha into the gitlink and opens a
# pull request. A repository with no such submodule is not a consumer.
# An equal or newer main pin is left alone, including on an open bump branch.
#
# When the pin-bump branch is absent or holds only pin-bump commits (commits
# that change nothing but submodule gitlinks), update_consumer rebuilds it from
# the default branch and force-pushes with a lease on the observed tip; an
# already-open pull request then has its title and body refreshed to the new
# sha. When the branch holds any other commit (fixes added so the new pin
# compiles), it commits the new gitlink on top and pushes without --force,
# leaving the open pull request's title and body alone; a rejected push is a
# failure and is never retried with force. The run summary names the path
# ("rebuild" or "append") taken for each consumer.
#
# Every bump pull request, whether newly opened or refreshed, is labeled
# `auto-bump` and asked to merge its current head once all "*" checks pass.
# Gitea ignores head_commit_id when scheduling auto-merge, so the scheduled
# merge is not pinned to the pushed head. Auto-merge is requested only when
# the base branch requires all status checks (enable_status_check with the
# "*" context; Gitea would otherwise merge at once); see
# scripts/auto_bump_pull_request.sh.
# A repository without such a rule is recorded as "auto-merge skipped".
#
# scripts/expected_consumers.txt names the repositories expected to pin MFTLib
# by submodule. The run reads and validates that list, then makes a read-only
# discovery pass over every candidate, then compares the repositories it found
# with the list, and only then bumps. Found exactly the listed consumers: bump
# them. No listed consumer and none found: dormant, exit 0. Any difference
# (a listed repository with no MFTLib submodule, a listed name never examined,
# a found consumer that is not listed): exit 1 before anything is cloned or
# pushed. A fan-out that bumps nothing while reporting green hides pin drift,
# which is how both consumers fell four MFTLib pull requests behind (#194); the
# list is what tells an intentional empty set from a broken detection.
#
# Without an open bump, matching consumer inputs (scripts/consumer_inputs.txt)
# are enough to skip opening a PR. The next bump carries those skipped commits.
#
# --dry-run makes every read and comparison a real run makes, records "would
# bump" or "would refresh" where a real run would write, and writes nothing: no
# push and no pull request, label or auto-merge call. It exits 3 when it plans
# any writes, even if a peer fails, so the writer can fan out and report any
# remaining failures. It exits 1 on validation failure or failure with no
# planned writes, and 0 when all checks succeed without planning a write.
#
# --skip-unchanged-open-bumps leaves an open bump alone if its pin or its
# consumer inputs already match the selected SHA. Scheduled ticks pass it;
# manual dispatch omits it so it can recover failed publication even after a
# docs-only advance. A same-pin recovery does not push again.
#
# Usage: sync_consumers.sh [--dry-run] [--skip-unchanged-open-bumps] <new-sha>
# Required env: GITEA_TOKEN, GITEA_URL
# Optional env: GITEA_OWNER (default schoen), SELF_REPO (default MFTLib),
#   EXPECTED_CONSUMERS_FILE (default scripts/expected_consumers.txt beside this
#   script; the workflow does not set it).
#
# Tests: bash scripts/sync_consumers.tests.sh

set -u
set -o pipefail

SCRIPT_DIRECTORY="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=scripts/mftlib_submodules.sh
source "$SCRIPT_DIRECTORY/mftlib_submodules.sh"
# shellcheck source=scripts/expected_consumers.sh
source "$SCRIPT_DIRECTORY/expected_consumers.sh"
# shellcheck source=scripts/auto_bump_pull_request.sh
source "$SCRIPT_DIRECTORY/auto_bump_pull_request.sh"
# shellcheck source=scripts/consumer_inputs.sh
source "$SCRIPT_DIRECTORY/consumer_inputs.sh"
# shellcheck source=scripts/sync_consumers_transport.sh
source "$SCRIPT_DIRECTORY/sync_consumers_transport.sh"
# shellcheck source=scripts/sync_consumers_pull_requests.sh
source "$SCRIPT_DIRECTORY/sync_consumers_pull_requests.sh"
# shellcheck source=scripts/sync_consumers_bump.sh
source "$SCRIPT_DIRECTORY/sync_consumers_bump.sh"
# shellcheck source=scripts/sync_consumers_discovery.sh
source "$SCRIPT_DIRECTORY/sync_consumers_discovery.sh"

GITEA_URL="${GITEA_URL:-}"
GITEA_OWNER="${GITEA_OWNER:-schoen}"
SELF_REPO="${SELF_REPO:-MFTLib}"
EXPECTED_CONSUMERS_FILE="${EXPECTED_CONSUMERS_FILE:-$SCRIPT_DIRECTORY/expected_consumers.txt}"

BRANCH="chore/mftlib-pin-bump"
GITMODULES_FILE=".gitmodules"
GITLINK_MODE="160000"

declare -a SUMMARY
DRY_RUN=0
WOULD_WRITE=0
PUSHED_HEAD_SHA=""
BOT_LOGIN=""
BOT_EMAIL=""

record() {
	# record <repo> <result> <detail>. Never pass a credential-bearing URL
	# here; detail lines get printed in the workflow log.
	SUMMARY+=("$(printf '%-28s %-18s %s' "$1" "$2" "$3")")
}

main() {
	DRY_RUN=0
	WOULD_WRITE=0
	SKIP_UNCHANGED_OPEN_BUMPS=0
	while [ $# -gt 0 ]; do
		case "$1" in
		--dry-run)
			DRY_RUN=1
			shift
			;;
		--skip-unchanged-open-bumps)
			SKIP_UNCHANGED_OPEN_BUMPS=1
			shift
			;;
		*) break ;;
		esac
	done
	NEW_SHA="${1:?usage: sync_consumers.sh [--dry-run] [--skip-unchanged-open-bumps] <new-sha>}"
	if [[ ! "$NEW_SHA" =~ ^[0-9a-fA-F]{40}$ ]]; then
		echo "sync_consumers.sh: invalid sha '$NEW_SHA' (must be a 40-char hex string)" >&2
		exit 1
	fi
	SHORT_SHA="${NEW_SHA:0:12}"
	if [ -z "$GITEA_URL" ]; then
		echo 'sync_consumers.sh: GITEA_URL env var is required' >&2
		exit 1
	fi
	SELF_REPO_URL="$GITEA_URL/$GITEA_OWNER/$SELF_REPO"
	: "${GITEA_TOKEN:?GITEA_TOKEN env var is required}"

	for tool in curl git jq base64; do
		if ! command -v "$tool" >/dev/null 2>&1; then
			echo "sync_consumers.sh: required tool '$tool' not found on PATH" >&2
			exit 1
		fi
	done

	local expected_consumers
	if ! expected_consumers="$(read_expected_consumers "$EXPECTED_CONSUMERS_FILE" "$SELF_REPO")"; then
		exit 1
	fi
	local expected_count
	expected_count="$(printf '%s' "$expected_consumers" | grep -c '' || true)"

	SCRATCH="$(mktemp -d)"
	trap 'rm -rf "$SCRATCH"' EXIT
	MFTLIB_HISTORY="$SCRATCH/mftlib-main.git"
	auth_header="Authorization: token $GITEA_TOKEN"

	SUMMARY=()
	EXAMINED_REPOS=""
	READ_FAILED_REPOS=""
	MATCHED_REPOS=""
	PLAN_REPOS=()
	PLAN_BRANCHES=()
	PLAN_CLONE_URLS=()
	PLAN_PATHS=()
	PLAN_STALE_PATHS=()
	candidates_seen=0
	matched=0
	attempted=0
	failed=0

	if ! OWNER_UID="$(resolve_owner_uid)" || [ -z "$OWNER_UID" ]; then
		echo "sync_consumers.sh: could not resolve a Gitea user id for owner '$GITEA_OWNER'" >&2
		exit 1
	fi

	if ! resolve_bot_identity; then
		echo "sync_consumers.sh: could not read the token owner's login and email from $GITEA_URL/api/v1/user; refusing to author bump commits without an identity Gitea can attribute" >&2
		exit 1
	fi

	local candidates
	if ! candidates="$(list_consumer_candidates)"; then
		echo "sync_consumers.sh: failed to list consumer candidate repositories from Gitea" >&2
		exit 1
	fi
	if [ -z "$candidates" ]; then
		echo "sync_consumers.sh: repos/search returned no repos for owner $GITEA_OWNER" >&2
		exit 1
	fi

	local name default_branch clone_url
	while IFS=$'\t' read -r name default_branch clone_url; do
		[ -z "$name" ] && continue
		discover_repo "$name" "$default_branch" "$clone_url"
	done <<<"$candidates"

	local consistent=1
	report_consumer_mismatches "$GITEA_OWNER" "$SELF_REPO" "$expected_consumers" \
		"$EXAMINED_REPOS" "$READ_FAILED_REPOS" "$MATCHED_REPOS" || consistent=0
	[ "$consistent" -eq 1 ] && bump_discovered_consumers

	echo
	echo "sync-consumers summary for sha $NEW_SHA:"
	printf '%-28s %-18s %s\n' "REPO" "RESULT" "DETAIL"
	for row in ${SUMMARY[@]+"${SUMMARY[@]}"}; do
		echo "$row"
	done
	echo "examined $candidates_seen repos, expected $expected_count consumers, matched $matched consumers, attempted $attempted bumps, $failed failed"

	if [ "$consistent" -eq 0 ]; then
		exit 1
	fi

	if [ "$expected_count" -eq 0 ] && [ "$matched" -eq 0 ] && [ "$failed" -eq 0 ]; then
		echo "sync_consumers.sh: dormant: $EXPECTED_CONSUMERS_LABEL lists no consumers and no repository owned by $GITEA_OWNER pins $SELF_REPO with a submodule gitlink; nothing to bump"
		exit 0
	fi

	if [ "$DRY_RUN" -eq 1 ] && [ "$WOULD_WRITE" -gt 0 ]; then
		echo "sync_consumers.sh: dry run: a real run would write to $WOULD_WRITE consumer(s)"
		exit 3
	fi

	# The writer reports partial failure even after bumping healthy consumers.
	if [ "$failed" -gt 0 ]; then
		echo "sync_consumers.sh: $failed of $attempted attempted repos failed and are still pinned to an older MFTLib" >&2
		exit 1
	fi

	if [ "$DRY_RUN" -eq 1 ]; then
		echo "sync_consumers.sh: dry run: nothing to write"
	fi
	exit 0
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
	main "$@"
fi
