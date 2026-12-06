#!/usr/bin/env bash
# Wait a trailing quiet window on a qualifying main push, then emit origin's
# exact refs/heads/main 40-character commit SHA on stdout. Diagnostics go to
# stderr without credentials.
#
# Env: MFTLIB_SYNC_SETTLE_SECONDS (optional non-negative integer, default 900).
# Tests: bash scripts/sync_consumers.tests.sh

set -u
set -o pipefail

settle_sleep() {
	local seconds="$1"
	if [ "$seconds" -gt 0 ]; then
		sleep "$seconds"
	fi
}

settle_read_main_tip() {
	git ls-remote --exit-code origin refs/heads/main
}

settle_before_sync() {
	if [ "$#" -ne 0 ]; then
		printf 'settle_before_sync.sh: unexpected arguments (expected none)\n' >&2
		return 1
	fi

	local settle_seconds="${MFTLIB_SYNC_SETTLE_SECONDS:-900}"
	if [[ ! "$settle_seconds" =~ ^[0-9]+$ ]] || ! [ "$settle_seconds" -ge 0 ] 2>/dev/null; then
		printf 'settle_before_sync.sh: invalid MFTLIB_SYNC_SETTLE_SECONDS %q (must be a representable non-negative integer)\n' "$settle_seconds" >&2
		return 1
	fi

	printf 'settle_before_sync.sh: waiting %ss for main pushes to settle\n' "$settle_seconds" >&2
	if ! settle_sleep "$settle_seconds"; then
		printf 'settle_before_sync.sh: wait interrupted; aborting without selecting a SHA\n' >&2
		return 1
	fi

	local raw_output
	if ! raw_output="$(settle_read_main_tip)"; then
		printf 'settle_before_sync.sh: failed to read refs/heads/main from origin\n' >&2
		return 1
	fi

	raw_output="${raw_output%$'\r'}"
	if [[ "$raw_output" == *$'\n'* ]] || [[ ! "$raw_output" =~ ^([0-9a-fA-F]{40})$'\t'refs/heads/main$ ]]; then
		printf 'settle_before_sync.sh: unexpected ls-remote output for refs/heads/main\n' >&2
		return 1
	fi

	local selected_sha="${BASH_REMATCH[1]}"
	printf 'settle_before_sync.sh: selected refs/heads/main at %s\n' "$selected_sha" >&2
	printf '%s\n' "$selected_sha"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
	settle_before_sync "$@"
fi
