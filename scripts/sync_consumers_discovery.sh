#!/usr/bin/env bash
# shellcheck disable=SC2154  # the run state comes from the sourcing script
# Discovery pass and bump loop of the consumer fan-out. Sourced by
# scripts/sync_consumers.sh.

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
