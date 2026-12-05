#!/usr/bin/env bash
# Expected-consumer list for the MFTLib consumer fan-out. Sourced by
# scripts/sync_consumers.sh and exercised directly by
# scripts/sync_consumers.tests.sh.
#
# Everything here is pure: no network, no git invocation, no global state. The
# list file names the repositories expected to pin MFTLib with a submodule; the
# comparison reports every difference between that declared set and the set a
# discovery pass found. Keeping both apart from the Gitea transport in
# sync_consumers.sh is what makes the dormant, bump and mismatch outcomes
# testable against fixture text alone.

EXPECTED_CONSUMERS_LABEL="scripts/expected_consumers.txt"

trim_blanks() {
	# trim_blanks <text>: echo the text without surrounding whitespace.
	local text="$1"
	text="${text#"${text%%[![:space:]]*}"}"
	text="${text%"${text##*[![:space:]]}"}"
	printf '%s' "$text"
}

list_contains() {
	# list_contains <newline_separated_names> <name>
	case $'\n'"$1"$'\n' in
	*$'\n'"$2"$'\n'*) return 0 ;;
	esac
	return 1
}

read_expected_consumers() {
	# read_expected_consumers <file> <self_repo>: echo each listed repository name
	# on its own line. Returns 1, naming the file, the line number and the
	# reason on standard error, for a missing or unreadable file, a name with a
	# slash or other whitespace, a duplicate, or the name of the self repository.
	local file="$1" self_repo="$2"
	local line name line_number=0 names=""
	if [ ! -f "$file" ] || [ ! -r "$file" ]; then
		echo "sync_consumers.sh: $file: expected-consumers file is missing or unreadable" >&2
		return 1
	fi
	while IFS= read -r line || [ -n "$line" ]; do
		line_number=$((line_number + 1))
		name="$(trim_blanks "${line%$'\r'}")"
		case "$name" in
		'' | '#'*) continue ;;
		*/*)
			echo "sync_consumers.sh: $file:$line_number: '$name' contains a slash; list the repository name only, without the owner" >&2
			return 1
			;;
		*[[:space:]]*)
			echo "sync_consumers.sh: $file:$line_number: '$name' contains whitespace; list one repository name per line" >&2
			return 1
			;;
		esac
		if [ "$name" = "$self_repo" ]; then
			echo "sync_consumers.sh: $file:$line_number: '$name' is this repository, which is never a consumer" >&2
			return 1
		fi
		if list_contains "$names" "$name"; then
			echo "sync_consumers.sh: $file:$line_number: '$name' is listed more than once" >&2
			return 1
		fi
		names+="$name"$'\n'
	done <"$file"
	printf '%s' "$names"
}

report_consumer_mismatches() {
	# report_consumer_mismatches <owner> <self_repo> <expected> <examined>
	# <read_failed> <matched>: each of the last four is a newline separated list
	# of repository names. Prints one line to standard error per difference
	# between the listed and the found consumers and returns 1 when there is any.
	# A repository whose files could not be read is neither found nor missing.
	local owner="$1" self_repo="$2" expected="$3" examined="$4" read_failed="$5" matched="$6"
	local name mismatches=0
	while IFS= read -r name; do
		[ -n "$name" ] || continue
		list_contains "$matched" "$name" && continue
		list_contains "$read_failed" "$name" && continue
		mismatches=$((mismatches + 1))
		if list_contains "$examined" "$name"; then
			echo "sync_consumers.sh: expected consumer $name is listed in $EXPECTED_CONSUMERS_LABEL but $owner/$name has no $self_repo submodule gitlink on its default branch; if it no longer pins $self_repo by submodule, remove it from that list" >&2
		else
			echo "sync_consumers.sh: expected consumer $name is listed in $EXPECTED_CONSUMERS_LABEL but no repository named $name owned by $owner was examined; check the spelling and that the bot can read it" >&2
		fi
	done <<<"$expected"
	while IFS= read -r name; do
		[ -n "$name" ] || continue
		list_contains "$expected" "$name" && continue
		mismatches=$((mismatches + 1))
		echo "sync_consumers.sh: $owner/$name pins $self_repo with a submodule gitlink but is not listed in $EXPECTED_CONSUMERS_LABEL; add $name to that file" >&2
	done <<<"$matched"
	[ "$mismatches" -eq 0 ]
}
