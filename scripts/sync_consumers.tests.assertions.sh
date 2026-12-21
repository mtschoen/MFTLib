#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2153,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Fixture Git isolation and the assertion helpers.
# Sourced by scripts/sync_consumers.tests.sh.

# Fixture Git isolation. Every git command below must touch only the owned
# local remotes and commit as the fixture identity, whatever the caller exported:
# a parent GIT_CONFIG_COUNT block can set remote.origin.pushurl and turn the
# "offline" seeding pushes into pushes to a real forge (issue 856). The identity
# lives in an owned global config, not in GIT_AUTHOR_* variables, because the
# script under test sets its bot identity with git config user.name.
isolate_git_environment() {
	local variable
	for variable in $(compgen -v | grep -E '^(GIT_CONFIG_(KEY|VALUE)_[0-9]+|GIT_(AUTHOR|COMMITTER)_(NAME|EMAIL|DATE))$'); do
		unset "$variable"
	done
	unset GIT_CONFIG GIT_CONFIG_COUNT GIT_CONFIG_PARAMETERS GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE \
		GIT_SSH GIT_SSH_COMMAND GIT_ASKPASS
	export HOME="$FIXTURE_ROOT/home"
	export XDG_CONFIG_HOME="$HOME/.config"
	mkdir -p "$XDG_CONFIG_HOME"
	export GIT_CONFIG_GLOBAL="$HOME/gitconfig"
	export GIT_CONFIG_NOSYSTEM=1
	export GIT_TERMINAL_PROMPT=0
	git config --file "$GIT_CONFIG_GLOBAL" user.name fixture
	git config --file "$GIT_CONFIG_GLOBAL" user.email fixture@example.invalid
}
isolate_git_environment

start_test() {
	CURRENT_TEST="$1"
	TESTS_RUN=$((TESTS_RUN + 1))
	printf '%s\n' "--- $1"
}

fail_assertion() {
	FAILURES=$((FAILURES + 1))
	printf 'FAIL [%s] %s\n' "$CURRENT_TEST" "$1" >&2
}

assert_equals() {
	# assert_equals <expected> <actual> <label>
	if [ "$1" != "$2" ]; then
		fail_assertion "$3: expected '$1', got '$2'"
	else
		printf 'ok   %s\n' "$3"
	fi
}

assert_contains() {
	# assert_contains <haystack> <needle> <label>
	case "$1" in
	*"$2"*) printf 'ok   %s\n' "$3" ;;
	*) fail_assertion "$3: '$2' not found in output" ;;
	esac
}

assert_contains_block() {
	# assert_contains_block <haystack> <label> <<'EOF'
	local haystack="$1" label="$2" needle=""
	IFS= read -r -d '' needle || :
	needle="${needle%$'\n'}"
	assert_contains "$haystack" "$needle" "$label"
}

assert_not_contains() {
	# assert_not_contains <haystack> <needle> <label>
	case "$1" in
	*"$2"*) fail_assertion "$3: '$2' unexpectedly found in output" ;;
	*) printf 'ok   %s\n' "$3" ;;
	esac
}

# Match command substitution's trailing-newline trimming without a process.
read_capture() {
	local -n captured="$1"
	captured=''
	if [[ ! -r "$2" ]]; then fail_assertion "cannot read capture: $2"; return 1; fi
	IFS= read -r -d '' captured <"$2" || :
	while [[ $captured == *$'\n' ]]; do captured=${captured%$'\n'}; done
}

assert_file_contains() {
	local file_text
	read_capture file_text "$1" || return
	assert_contains "$file_text" "$2" "$3"
}

assert_file_not_contains() {
	local file_text
	read_capture file_text "$1" || return
	assert_not_contains "$file_text" "$2" "$3"
}

assert_file_equals() {
	local file_text
	read_capture file_text "$2" || return
	assert_equals "$1" "$file_text" "$3"
}
