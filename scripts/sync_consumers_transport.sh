#!/usr/bin/env bash
# shellcheck disable=SC2154  # auth_header and SCRATCH come from the sourcing script
# Gitea transport for the consumer fan-out: the REST reads of a consumer's
# files, gitlinks and candidate list, and the token-owner lookups. Sourced by
# scripts/sync_consumers.sh; the tests replace these functions with fixtures.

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
