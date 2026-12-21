#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2153,SC2154  # the run state is shared with the sourcing script
# Gitlink comparison, bump commit and push of one consumer. Sourced by
# scripts/sync_consumers.sh.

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
