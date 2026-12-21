#!/usr/bin/env bash
# shellcheck disable=SC2154  # auth_header and SCRATCH come from the sourcing script
# Pull request side of the consumer fan-out: finding, opening and refreshing
# the bump pull request of one consumer. Sourced by scripts/sync_consumers.sh.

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
