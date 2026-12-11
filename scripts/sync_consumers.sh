#!/usr/bin/env bash
# The discovery and bump workflow remains together to keep its shared state and write boundary visible.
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

authed_url() {
	# authed_url <clone_url>: embed claude-code:GITEA_TOKEN as basic-auth
	# credentials in a git-smart-HTTP URL. The REST API accepts an
	# `Authorization: token` header, but that is an API-only convention;
	# git's own HTTP transport wants credentials in the URL (or a
	# credential helper), so clone/push use this form instead.
	local url="$1"
	local scheme="${url%%://*}"
	local rest="${url#*://}"
	printf '%s://claude-code:%s@%s' "$scheme" "$GITEA_TOKEN" "$rest"
}

uri_encode() {
	printf '%s' "$1" | jq -sRr @uri
}

is_unsigned_integer() {
	case "$1" in
	'' | *[!0-9]*) return 1 ;;
	esac
}

api_contents() {
	# api_contents <repo> <branch> <path>: fetch one path's contents-API
	# document into $SCRATCH/contents.json. Returns 2 when the path does not
	# exist on that branch and 1 on any other transport failure.
	local repo="$1" branch="$2" path="$3"
	local encoded_branch encoded_path http_status
	encoded_branch="$(uri_encode "$branch")"
	encoded_path="$(uri_encode "$path")"
	http_status="$(curl -sS -o "$SCRATCH/contents.json" -w '%{http_code}' -H "$auth_header" \
		"$GITEA_URL/api/v1/repos/$GITEA_OWNER/$repo/contents/$encoded_path?ref=$encoded_branch")" || return 1
	case "$http_status" in
	200) return 0 ;;
	404) return 2 ;;
	*) return 1 ;;
	esac
}

api_read_file() {
	# api_read_file <repo> <branch> <path>: echo a text file's decoded
	# contents. Returns the same codes as api_contents.
	local repo="$1" branch="$2" path="$3"
	local decoded
	api_contents "$repo" "$branch" "$path" || return $?
	decoded="$(jq -r '.content // empty' "$SCRATCH/contents.json" | tr -d '\n' | base64 -d)" || return 1
	printf '%s' "$decoded"
}

api_read_gitlink_sha() {
	# api_read_gitlink_sha <repo> <branch> <submodule_path>: echo the commit sha
	# the gitlink at that path records. Returns 2 when the path does not exist
	# on that branch and 1 when it exists but is not a usable submodule gitlink,
	# so a malformed entry can never be committed into a consumer.
	local repo="$1" branch="$2" path="$3"
	local entry_type sha
	api_contents "$repo" "$branch" "$path" || return $?
	entry_type="$(jq -r '.type // empty' "$SCRATCH/contents.json")"
	[ "$entry_type" = "submodule" ] || return 1
	sha="$(jq -r '.sha // empty' "$SCRATCH/contents.json")"
	case "$sha" in
	'' | *[!0-9a-fA-F]*) return 1 ;;
	esac
	printf '%s' "$sha"
}

resolve_bot_identity() {
	# resolve_bot_identity: read the token owner's login and primary email from
	# GET /api/v1/user into BOT_LOGIN and BOT_EMAIL, so bump commits are
	# authored with an email Gitea maps to that account (author.login set).
	# Returns 1 when either field is missing; there is no fallback identity.
	local response status
	response="$SCRATCH/bot_user.json"
	status="$(curl -sS -o "$response" -w '%{http_code}' -H "$auth_header" \
		"$GITEA_URL/api/v1/user")" || return 1
	[ "$status" = "200" ] || return 1
	BOT_LOGIN="$(jq -r '.login // empty' "$response" 2>/dev/null)" || return 1
	BOT_EMAIL="$(jq -r '.email // empty' "$response" 2>/dev/null)" || return 1
	[ -n "$BOT_LOGIN" ] && [ -n "$BOT_EMAIL" ]
}

resolve_owner_uid() {
	local body
	body="$(curl -sSf -H "$auth_header" "$GITEA_URL/api/v1/users/$GITEA_OWNER")" || return 1
	printf '%s' "$body" | jq -r '.id // empty'
}

list_consumer_candidates() {
	# Print "name<TAB>default_branch<TAB>clone_url" for every repo owned by
	# GITEA_OWNER, paginating repos/search until a short page is returned.
	local page=1
	local limit=50
	while :; do
		local body
		body="$(curl -sSf -H "$auth_header" \
			"$GITEA_URL/api/v1/repos/search?uid=$OWNER_UID&exclusive=true&limit=$limit&page=$page")" || return 1
		local count
		count="$(printf '%s' "$body" | jq -r '.data | length // empty' 2>/dev/null)" || return 1
		is_unsigned_integer "$count" || return 1
		[ "$count" -eq 0 ] && break
		printf '%s' "$body" | jq -r '.data[] | [.name, .default_branch, .clone_url] | @tsv' || return 1
		[ "$count" -lt "$limit" ] && break
		page=$((page + 1))
	done
}

bump_gitlink() {
	# bump_gitlink <repo_dir> <branch> <newline_separated_paths> <bump_path>:
	# commit the new sha into every listed gitlink. The rebuild path creates
	# BRANCH from the checked-out default branch; the append path checks out the
	# existing remote BRANCH tip first. Exits 3 when the append path has nothing
	# to commit because the tip already carries the pin.
	local repo_dir="$1" branch="$2" paths="$3" bump_path="$4"
	local path
	(
		cd "$repo_dir" || exit 1
		git config user.name "$BOT_LOGIN"
		git config user.email "$BOT_EMAIL"
		if [ "$bump_path" = "append" ]; then
			git checkout --quiet -B "$branch" "origin/$branch"
		else
			git checkout --quiet -b "$branch"
		fi
		while IFS= read -r path; do
			[ -n "$path" ] || continue
			# --cacheinfo writes the gitlink straight into the index. The new
			# MFTLib commit is absent from this clone and never needs to be
			# present, because nothing here checks the submodule out.
			git update-index --cacheinfo "$GITLINK_MODE,$NEW_SHA,$path" || exit 1
		done <<<"$paths"
		if [ "$bump_path" = "append" ] && git diff --cached --quiet; then
			exit 3
		fi
		git commit --quiet -m "chore: bump MFTLib pin to $SHORT_SHA"
	)
}

branch_has_only_pin_commits() {
	# branch_has_only_pin_commits <repo_dir> <default_branch>: returns 0 when
	# every commit reachable from origin/BRANCH but not from origin/<default>
	# is a plain (non-merge) commit whose every change modifies a gitlink, or
	# when there is no such commit. Returns 1 when anything else is on the
	# branch and 2 when history cannot be read.
	local repo_dir="$1" default_branch="$2"
	local range="origin/$default_branch..origin/$BRANCH"
	local merges commits commit changes line old_mode new_mode status
	merges="$(git -C "$repo_dir" rev-list --min-parents=2 "$range")" || return 2
	[ -n "$merges" ] && return 1
	commits="$(git -C "$repo_dir" rev-list "$range")" || return 2
	for commit in $commits; do
		changes="$(git -C "$repo_dir" diff-tree --no-commit-id -r --root --raw "$commit")" || return 2
		[ -n "$changes" ] || return 1
		while IFS= read -r line; do
			read -r old_mode new_mode _ _ status _ <<<"$line"
			[ "$old_mode" = ":$GITLINK_MODE" ] && [ "$new_mode" = "$GITLINK_MODE" ] && [ "$status" = "M" ] || return 1
		done <<<"$changes"
	done
	return 0
}

find_open_pull_request_index() {
	# find_open_pull_request_index <repo> <base_branch> <head_branch>: echo the
	# index of the single open pull request for that base/head pair.
	#
	# GET /pulls/{base}/{head} returns the oldest pull request for a branch
	# pair on this Gitea regardless of state, not the open one: sync-consumers
	# job 92400 on MFTLib push c029d31 used it and PATCHed file-wizard's
	# long-closed PR 441 instead of its open PR 478, because file-wizard has
	# carried eleven pull requests on chore/mftlib-pin-bump over time. This
	# instead lists open pull requests (state=open, base_branch filtered
	# server-side) and matches head client-side; this Gitea's live
	# swagger.v1.json documents no head filter on the list endpoint. Returns 2
	# when no open pull request matches, 3 when more than one does (never
	# guess which to update), and 1 on any other transport failure.
	local repo="$1" base_branch="$2" head_branch="$3"
	local encoded_base page limit body count matches match_count
	encoded_base="$(uri_encode "$base_branch")"
	page=1
	limit=50
	matches=""
	while :; do
		body="$(curl -sSf -H "$auth_header" \
			"$GITEA_URL/api/v1/repos/$GITEA_OWNER/$repo/pulls?state=open&base_branch=$encoded_base&limit=$limit&page=$page")" || return 1
		count="$(printf '%s' "$body" | jq -r 'length // empty' 2>/dev/null)" || return 1
		is_unsigned_integer "$count" || return 1
		[ "$count" -eq 0 ] && break
		matches+="$(printf '%s' "$body" | jq -r --arg head "$head_branch" '.[] | select(.head.ref == $head) | .number')"$'\n'
		[ "$count" -lt "$limit" ] && break
		page=$((page + 1))
	done

	matches="$(printf '%s' "$matches" | sed '/^$/d')"
	if [ -z "$matches" ]; then
		return 2
	fi
	match_count="$(printf '%s\n' "$matches" | wc -l | tr -d ' ')"
	if [ "$match_count" -ne 1 ]; then
		return 3
	fi
	printf '%s' "$matches"
}

update_pull_request() {
	# update_pull_request <repo> <index> <title> <body>: PATCH an existing pull
	# request's title and body. Echoes the pull request's html_url on success.
	# The deployed Gitea (1.27.1, per its live swagger.v1.json) documents only
	# 201 for a successful PATCH here, matching the 201 the create call already
	# treats as success below; 200 is also accepted in case a future Gitea
	# version returns it instead.
	local repo="$1" index="$2" title="$3" body="$4"
	local patch_body patch_response patch_status
	patch_body="$(jq -n --arg title "$title" --arg body "$body" '{title: $title, body: $body}')"
	patch_response="$SCRATCH/pr_patch_response.json"
	patch_status="$(curl -sS -o "$patch_response" -w '%{http_code}' -X PATCH \
		-H "$auth_header" -H "Content-Type: application/json" \
		--data-binary "$patch_body" \
		"$GITEA_URL/api/v1/repos/$GITEA_OWNER/$repo/pulls/$index")"
	case "$patch_status" in
	200 | 201) ;;
	*) return 1 ;;
	esac
	jq -r '.html_url // empty' "$patch_response"
}

pull_request_body() {
	# pull_request_body <detail>: the description for a pin-bump pull request.
	# The "## Problem" section is what pr-crew's problem-fit check reads on a
	# pull request that links no issue; without it the reviewer holds an
	# otherwise A-graded bump at Grade B (git-wizard#272, file-wizard#520).
	local detail="$1"
	printf "## Problem\n\nMFTLib \`main\` moved to %s and this consumer still pinned the previous commit. The pin follows MFTLib \`main\`.\n\n## Summary\n\nAutomated update of the %s submodule gitlink to %s by sync-consumers." \
		"$NEW_SHA" "$detail" "$NEW_SHA"
}

dry_run_stops_before_write() {
	# dry_run_stops_before_write <repo> <result> <detail>: in a dry run, record
	# the write a real run would make here and return 0 so the caller stops
	# before it; otherwise return 1 and let the caller write.
	[ "$DRY_RUN" -eq 1 ] || return 1
	WOULD_WRITE=$((WOULD_WRITE + 1))
	record "$1" "$2" "$3"
	return 0
}

refresh_existing_pull_request() {
	# refresh_existing_pull_request <repo> <base_branch> <newline_separated_paths> [bump_path]
	# Called after a create conflict or when the open bump already pins NEW_SHA.
	# Find its index and, on the rebuild path, PATCH its title and body to name the sha
	# the branch now pins, instead of leaving the wording from when the pull
	# request was first opened (file-wizard#478).
	local repo="$1" base_branch="$2" paths="$3" bump_path="${4:-rebuild}"
	local detail title body index exit_code url
	if dry_run_stops_before_write "$repo" "would refresh" "path=$bump_path: open $BRANCH already pins $SHORT_SHA"; then
		return 0
	fi
	detail="${paths//$'\n'/, }"
	title="chore: bump MFTLib pin to $SHORT_SHA"
	body="$(pull_request_body "$detail")"

	index="$(find_open_pull_request_index "$repo" "$base_branch" "$BRANCH")"
	exit_code=$?
	case "$exit_code" in
	0) ;;
	2)
		record "$repo" "failed" "cannot refresh: no pull request is open for $BRANCH against $base_branch"
		return 1
		;;
	3)
		record "$repo" "failed" "cannot refresh: more than one pull request is open for $BRANCH against $base_branch; refusing to guess which to update"
		return 1
		;;
	*)
		record "$repo" "failed" "could not look up the open pull request for $BRANCH"
		return 1
		;;
	esac

	if [ "$bump_path" = "append" ]; then
		record "$repo" "updated" "path=append: pin commit for $SHORT_SHA on $BRANCH, PR #$index title/body left alone"
		finalize_pull_request "$repo" "$base_branch" "$index" "$PUSHED_HEAD_SHA"
		return 0
	fi

	if ! url="$(update_pull_request "$repo" "$index" "$title" "$body")"; then
		record "$repo" "failed" "PR update (PATCH) failed for #$index"
		return 1
	fi

	record "$repo" "updated" "path=rebuild: PR #$index refreshed to $SHORT_SHA (${url:-no url})"
	finalize_pull_request "$repo" "$base_branch" "$index" "$PUSHED_HEAD_SHA"
	return 0
}

open_pull_request() {
	# open_pull_request <repo> <base_branch> <newline_separated_paths> [bump_path]
	local repo="$1" base_branch="$2" paths="$3" bump_path="${4:-rebuild}"
	local detail pr_body pr_status pr_response label_id
	detail="${paths//$'\n'/, }"
	label_id="$(ensure_auto_bump_label_id "$repo")" || label_id=""
	if [ -n "$label_id" ]; then
		pr_body="$(jq -cn --arg title "chore: bump MFTLib pin to $SHORT_SHA" \
			--arg head "$BRANCH" --arg base "$base_branch" \
			--arg body "$(pull_request_body "$detail")" --argjson label_id "$label_id" \
			'{title: $title, head: $head, base: $base, body: $body, labels: [$label_id]}')"
	else
		pr_body="$(jq -cn --arg title "chore: bump MFTLib pin to $SHORT_SHA" \
			--arg head "$BRANCH" --arg base "$base_branch" \
			--arg body "$(pull_request_body "$detail")" \
			'{title: $title, head: $head, base: $base, body: $body}')"
	fi
	pr_response="$SCRATCH/pr_response.json"
	pr_status="$(curl -sS -o "$pr_response" -w '%{http_code}' -X POST \
		-H "$auth_header" -H "Content-Type: application/json" \
		--data-binary "$pr_body" \
		"$GITEA_URL/api/v1/repos/$GITEA_OWNER/$repo/pulls")"

	case "$pr_status" in
	200 | 201)
		record "$repo" "updated" "path=$bump_path: PR opened ($(jq -r '.html_url // "no url"' "$pr_response"))"
		finalize_pull_request "$repo" "$base_branch" "$(jq -r '.number // empty' "$pr_response")" "$PUSHED_HEAD_SHA"
		return 0
		;;
	409)
		refresh_existing_pull_request "$repo" "$base_branch" "$paths" "$bump_path"
		return $?
		;;
	*)
		record "$repo" "failed" "PR create returned $pr_status"
		return 1
		;;
	esac
}

compare_pins() {
	# Return 0 if all pins match, 1 if a bump is needed, 2 on a read error,
	# and 3 if any pin would roll back. Never undo even one newer pin.
	local repo_dir="$1" ref="$2" paths="$3"
	local path entry mode pin object_type needs_bump=0
	while IFS= read -r path; do
		entry="$(git -C "$repo_dir" ls-tree "$ref" -- ":(literal)$path")" || return 2
		read -r mode _ pin _ <<<"$entry"
		if [ "$mode" = "$GITLINK_MODE" ] && [ "$pin" = "$NEW_SHA" ]; then
			continue
		fi
		needs_bump=1
		[ "$mode" = "$GITLINK_MODE" ] || continue
		object_type="$(git --git-dir="$MFTLIB_HISTORY" cat-file --batch-check='%(objecttype)' <<<"$pin")" || return 2
		[ "$object_type" = commit ] || continue
		git --git-dir="$MFTLIB_HISTORY" merge-base --is-ancestor "$NEW_SHA" "$pin"
		case $? in
		1) continue ;;
		0) ;;
		*) return 2 ;;
		esac
		git --git-dir="$MFTLIB_HISTORY" merge-base --is-ancestor "$pin" HEAD
		case $? in
		0) return 3 ;;
		1) ;;
		*) return 2 ;;
		esac
	done <<<"$paths"
	return "$needs_bump"
}

pins_have_no_consumer_changes() {
	# pins_have_no_consumer_changes <repo_dir> <ref> <paths>: returns 0 when every
	# gitlink at <ref> records NEW_SHA or a commit of MFTLib main whose
	# consumer inputs (scripts/consumer_inputs.txt) equal NEW_SHA's, so a bump
	# would change nothing the consumer builds. Returns 1 for any other pin,
	# including one absent from main's history, and for a comparison that
	# cannot be made: the bump then proceeds. A skipped commit is carried by the
	# next bump that does change an input, because that bump pins main's tip.
	local repo_dir="$1" ref="$2" paths="$3"
	local path entry mode pin object_type
	while IFS= read -r path; do
		entry="$(git -C "$repo_dir" ls-tree "$ref" -- ":(literal)$path")" || return 1
		read -r mode _ pin _ <<<"$entry"
		[ "$mode" = "$GITLINK_MODE" ] || return 1
		[ "$pin" = "$NEW_SHA" ] && continue
		object_type="$(git --git-dir="$MFTLIB_HISTORY" cat-file --batch-check='%(objecttype)' <<<"$pin")" || return 1
		[ "$object_type" = commit ] || return 1
		git --git-dir="$MFTLIB_HISTORY" merge-base --is-ancestor "$pin" "$NEW_SHA" || return 1
		consumer_inputs_changed "$MFTLIB_HISTORY" "$pin" "$NEW_SHA"
		[ $? -eq 1 ] || return 1
	done <<<"$paths"
	return 0
}

update_consumer() {
	local repo="$1" branch="$2" clone_url="$3" paths="$4" stale_paths="$5"
	local repo_dir="$SCRATCH/$repo"
	rm -rf "$repo_dir"

	local push_url open_bump=false
	push_url="$(authed_url "$clone_url")"

	# Look up the PR before cloning: a PR that just merged is represented by
	# the fresh default branch, not by a surviving closed bump ref.
	find_open_pull_request_index "$repo" "$branch" "$BRANCH" >/dev/null
	case $? in
	0) open_bump=true ;;
	2) ;;
	*)
		record "$repo" "failed" "could not identify the open pull request for $BRANCH"
		return 1
		;;
	esac

	# No --recurse-submodules: the consumer's submodule content is irrelevant
	# to a gitlink bump, and fetching it would pull all of MFTLib's history.
	if ! git clone --quiet --depth 1 --branch "$branch" "$push_url" "$repo_dir" >/dev/null 2>&1; then
		record "$repo" "failed" "clone of $branch failed"
		return 1
	fi

	local bump_path="rebuild" remote_heads expected_branch_tip=""
	if ! remote_heads="$(git -C "$repo_dir" ls-remote --heads origin "refs/heads/$BRANCH" 2>/dev/null)"; then
		record "$repo" "failed" "could not look up $BRANCH on the remote"
		return 1
	fi
	if [ "$open_bump" = true ] && [ -z "$remote_heads" ]; then
		record "$repo" "failed" "open pull request branch $BRANCH disappeared; retry against the current refs"
		return 1
	fi
	if [ -n "$remote_heads" ]; then
		if [ "$(git -C "$repo_dir" rev-parse --is-shallow-repository)" = "true" ]; then
			if ! git -C "$repo_dir" fetch --quiet --unshallow origin >/dev/null 2>&1; then
				record "$repo" "failed" "could not fetch history of $branch"
				return 1
			fi
		fi
		if ! git -C "$repo_dir" fetch --quiet origin "+refs/heads/$BRANCH:refs/remotes/origin/$BRANCH" >/dev/null 2>&1; then
			record "$repo" "failed" "could not fetch existing $BRANCH"
			return 1
		fi
		expected_branch_tip="$(git -C "$repo_dir" rev-parse "refs/remotes/origin/$BRANCH")"
		branch_has_only_pin_commits "$repo_dir" "$branch"
		case $? in
		0) bump_path="rebuild" ;;
		1) bump_path="append" ;;
		*)
			record "$repo" "failed" "could not inspect commits on $BRANCH"
			return 1
			;;
		esac
	fi

	local ref
	local -a pin_refs=("refs/heads/$branch")
	if [ "$open_bump" = true ]; then
		pin_refs+=("$expected_branch_tip")
	fi
	for ref in "${pin_refs[@]}"; do
		compare_pins "$repo_dir" "$ref" "$paths"
		case $? in
		0)
			if [ "$ref" = "$expected_branch_tip" ]; then
				if [ "${SKIP_UNCHANGED_OPEN_BUMPS:-0}" -eq 1 ]; then
					record "$repo" "skipped" "open $BRANCH already pins $SHORT_SHA"
					return 0
				fi
				# The push may have succeeded before PR publication failed.
				PUSHED_HEAD_SHA="$expected_branch_tip"
				refresh_existing_pull_request "$repo" "$branch" "$stale_paths" "$bump_path"
				return $?
			fi
			record "$repo" "skipped" "gitlinks at $ref already pin $SHORT_SHA"
			return 0
			;;
		1)
			# An open bump, not the default pin, decides whether a scheduled tick is idle.
			if { [ "$open_bump" = false ] ||
				[[ "$ref" = "$expected_branch_tip" && "${SKIP_UNCHANGED_OPEN_BUMPS:-0}" -eq 1 ]]; } &&
				pins_have_no_consumer_changes "$repo_dir" "$ref" "$paths"; then
				record "$repo" "skipped" "gitlinks at $ref differ from $SHORT_SHA only outside the consumer inputs"
				return 0
			fi
			;;
		3)
			record "$repo" "skipped" "gitlinks at $ref include a newer main commit"
			return 0
			;;
		*)
			record "$repo" "failed" "could not compare gitlinks at $ref with MFTLib main"
			return 1
			;;
		esac
	done

	if dry_run_stops_before_write "$repo" "would bump" "path=$bump_path: $BRANCH to $SHORT_SHA"; then
		return 0
	fi
	local nothing_to_commit=0
	bump_gitlink "$repo_dir" "$BRANCH" "$stale_paths" "$bump_path"
	case $? in
	0) ;;
	3) nothing_to_commit=1 ;;
	*)
		record "$repo" "failed" "path=$bump_path: local gitlink commit failed"
		return 1
		;;
	esac

	if [ "$bump_path" = "append" ]; then
		if [ "$nothing_to_commit" -eq 0 ] && ! git -C "$repo_dir" push --quiet "$push_url" "HEAD:refs/heads/$BRANCH" >/dev/null 2>&1; then
			record "$repo" "failed" "path=append: push to $BRANCH rejected (non-fast-forward or error), not retried with force"
			return 1
		fi
	elif ! git -C "$repo_dir" push --quiet --force-with-lease="refs/heads/$BRANCH:$expected_branch_tip" "$push_url" "HEAD:refs/heads/$BRANCH" >/dev/null 2>&1; then
		record "$repo" "failed" "path=rebuild: force-push to $BRANCH failed"
		return 1
	fi

	PUSHED_HEAD_SHA="$(git -C "$repo_dir" rev-parse HEAD)"
	open_pull_request "$repo" "$branch" "$stale_paths" "$bump_path"
}

discover_repo() {
	# discover_repo <repo> <default_branch> <clone_url>: read-only. Reads the
	# candidate's .gitmodules and gitlinks and records what a bump would need in
	# the EXAMINED_REPOS, READ_FAILED_REPOS, MATCHED_REPOS and PLAN_* lists;
	# nothing is cloned or pushed here.
	local repo="$1" branch="$2" clone_url="$3"
	[ "$repo" = "$SELF_REPO" ] && return 0
	candidates_seen=$((candidates_seen + 1))
	EXAMINED_REPOS+="$repo"$'\n'

	local gitmodules exit_code
	gitmodules="$(api_read_file "$repo" "$branch" "$GITMODULES_FILE")"
	exit_code=$?
	if [ "$exit_code" -eq 2 ]; then
		return 0 # no submodules at all, so nothing pins MFTLib
	fi
	if [ "$exit_code" -ne 0 ]; then
		READ_FAILED_REPOS+="$repo"$'\n'
		attempted=$((attempted + 1))
		failed=$((failed + 1))
		record "$repo" "failed" "could not read $GITMODULES_FILE"
		return 0
	fi

	local paths
	paths="$(mftlib_submodule_paths "$SELF_REPO_URL" "$clone_url" "$gitmodules")"
	if [ -z "$paths" ]; then
		return 0 # has submodules, none of them MFTLib
	fi
	local path current_sha stale_paths=""
	while IFS= read -r path; do
		[ -n "$path" ] || continue
		current_sha="$(api_read_gitlink_sha "$repo" "$branch" "$path")"
		exit_code=$?
		if [ "$exit_code" -ne 0 ]; then
			READ_FAILED_REPOS+="$repo"$'\n'
			attempted=$((attempted + 1))
			failed=$((failed + 1))
			record "$repo" "failed" "$path is declared in $GITMODULES_FILE but is not a readable gitlink"
			return 0
		fi
		if [ "$current_sha" != "$NEW_SHA" ]; then
			stale_paths+="$path"$'\n'
		fi
	done <<<"$paths"

	matched=$((matched + 1))
	MATCHED_REPOS+="$repo"$'\n'
	PLAN_REPOS+=("$repo")
	PLAN_BRANCHES+=("$branch")
	PLAN_CLONE_URLS+=("$clone_url")
	PLAN_PATHS+=("$paths")
	PLAN_STALE_PATHS+=("${stale_paths%$'\n'}")
}

bump_discovered_consumers() {
	# bump_discovered_consumers: bump every consumer discover_repo planned,
	# skipping the ones whose gitlinks already record NEW_SHA.
	local index repo
	for index in "${!PLAN_REPOS[@]}"; do
		repo="${PLAN_REPOS[$index]}"
		if [ -z "${PLAN_STALE_PATHS[$index]}" ]; then
			record "$repo" "skipped" "already pinned to $SHORT_SHA"
			continue
		fi
		attempted=$((attempted + 1))
		if [ ! -d "$MFTLIB_HISTORY" ] && ! {
			git clone --quiet --bare --reject-shallow --single-branch --no-tags --branch main \
				"$(authed_url "$SELF_REPO_URL.git")" "$MFTLIB_HISTORY" &&
				git --git-dir="$MFTLIB_HISTORY" merge-base --is-ancestor "$NEW_SHA" HEAD
		} >/dev/null 2>&1; then
			record "$repo" "failed" "could not verify pin $SHORT_SHA in MFTLib main history"
			failed=$((failed + 1))
			return
		fi
		if ! update_consumer "$repo" "${PLAN_BRANCHES[$index]}" "${PLAN_CLONE_URLS[$index]}" \
			"${PLAN_PATHS[$index]}" "${PLAN_STALE_PATHS[$index]}"; then
			failed=$((failed + 1))
		fi
	done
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
