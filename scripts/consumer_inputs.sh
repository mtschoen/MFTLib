#!/usr/bin/env bash
# Decide whether a range of MFTLib commits changed anything a consumer builds.
# Sourced by scripts/sync_consumers.sh and exercised by
# scripts/sync_consumers.tests.sh; run directly with two commits to answer for
# a pair, or `--replay <count>` to list the last <count> first-parent commits of
# HEAD and whether each would bump:
#
#   bash scripts/consumer_inputs.sh <old-commit> <new-commit>   (exit 0 changed, 1 unchanged)
#   bash scripts/consumer_inputs.sh --replay 20

CONSUMER_INPUTS_FILE="${CONSUMER_INPUTS_FILE:-$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/consumer_inputs.txt}"

consumer_inputs_pathspecs() {
	# Print the pathspecs, one per line, without comments and blank lines.
	local line
	while IFS= read -r line || [ -n "$line" ]; do
		line="${line%$'\r'}"
		case "$line" in
		'' | '#'*) continue ;;
		esac
		printf '%s\n' "$line"
	done <"$CONSUMER_INPUTS_FILE"
}

consumer_inputs_changed() {
	# consumer_inputs_changed <git_dir> <old_commit> <new_commit>: returns 0
	# when the listed paths differ between the commits, 1 when they are
	# identical, 2 when the comparison cannot be made (an unreadable list, an
	# empty list, or a commit missing from the repository).
	local git_dir="$1" old_commit="$2" new_commit="$3"
	local -a pathspecs=()
	local pathspec
	while IFS= read -r pathspec; do
		pathspecs+=(":(literal)$pathspec")
	done < <(consumer_inputs_pathspecs)
	[ "${#pathspecs[@]}" -gt 0 ] || return 2
	git --git-dir="$git_dir" diff --quiet "$old_commit" "$new_commit" -- "${pathspecs[@]}" 2>/dev/null
	case $? in
	0) return 1 ;;
	1) return 0 ;;
	*) return 2 ;;
	esac
}

consumer_inputs_replay() {
	# consumer_inputs_replay <count>: for each of the last <count> first-parent
	# commits of HEAD, print whether it changed a consumer input on its own.
	local count="$1" git_dir sha parent verdict
	git_dir="$(git rev-parse --git-dir)" || return 1
	while read -r sha parent; do
		[ -n "$parent" ] || continue
		consumer_inputs_changed "$git_dir" "$parent" "$sha"
		case $? in
		0) verdict="BUMP" ;;
		1) verdict="skip" ;;
		*) verdict="error" ;;
		esac
		printf '%s %s %s\n' "$verdict" "${sha:0:10}" "$(git log -1 --format=%s "$sha")"
	done < <(git rev-list --first-parent --parents -n "$count" HEAD | awk '{print $1, $2}')
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
	set -u
	if [ "${1:-}" = "--replay" ]; then
		consumer_inputs_replay "${2:?usage: consumer_inputs.sh --replay <count>}"
	else
		consumer_inputs_changed "$(git rev-parse --git-dir)" "${1:?usage: consumer_inputs.sh <old> <new>}" "${2:?usage: consumer_inputs.sh <old> <new>}"
	fi
fi
