#!/usr/bin/env bash
# Offline dispatcher contracts with gate and executable boundary doubles.
# shellcheck disable=SC1091 # the sources are resolved from $root at run time, so no static path names them
# shellcheck disable=SC2329 # the stub functions below are called indirectly by the sourced code under test
set -uo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$root/tools/ci-preflight.sh" || exit 1
source "$root/scripts/changed-files.sh" || exit 1
source "$root/scripts/ci-changed-files.sh" || exit 1
# The cases run in this one shell wherever they can: on Windows every fork (a command substitution, a pipeline, a
# subshell or an external tool) costs tens of milliseconds, so output is captured through a file and parsed with
# builtins. A case keeps a subshell only where it changes shell state the dispatcher would otherwise leak, and says so.
# The dispatcher's own subshells (each gate, the classifier) are part of the contract under test and stay.
real_functions="$(declare -f preflight_execute preflight_changed_paths)"
real_functions="${real_functions/preflight_execute ()/real_preflight_execute ()}"
eval "${real_functions/preflight_changed_paths ()/real_preflight_changed_paths ()}"
mkdir -p "$root/artifacts" || exit 1
scratch="$(mktemp -d "$root/artifacts/ci-preflight-tests.XXXXXXXX")" || exit 1
trap 'rm -rf -- "$scratch"' EXIT
# The scratch directory sits inside this checkout; the ceiling keeps every real Git call below it from ever
# reaching the checkout's own repository, even if a fixture repository failed to initialize.
export GIT_CEILING_DIRECTORIES="$scratch"
capture="$scratch/capture"

# Reads a captured file into the named variable, dropping trailing newlines as a command substitution does.
# The assignment is printf -v, not a name reference: macOS ships bash 3.2, which has none.
read_capture() {
    local captured_text=''
    IFS= read -r -d '' captured_text < "$2" || true
    captured_text="${captured_text%"${captured_text##*[!$'\n']}"}"
    printf -v "$1" '%s' "$captured_text"
}
# Variables that only read_capture assigns, by name.
cli_output='' git_calls='' emitted_outputs='' file_text=''

# Sets line_count to the number of lines of $1 equal to $2 (grep -cx).
count_exact_lines() {
    local line
    line_count=0
    while IFS= read -r line; do
        [[ "$line" == "$2" ]] && line_count=$((line_count + 1))
    done <<< "$1"
}

# Sets line_count to the number of lines of $1 that contain $2 (grep -c with a fixed string).
count_lines_containing() {
    local line
    line_count=0
    while IFS= read -r line; do
        [[ "$line" == *"$2"* ]] && line_count=$((line_count + 1))
    done <<< "$1"
}

failures=0
checks=0
assert_contains() {
    checks=$((checks + 1))
    if [[ "$1" != *"$2"* ]]; then
        printf 'FAIL: missing %s in %s\n' "$2" "$1" >&2
        failures=$((failures + 1))
    fi
}
assert_equal() {
    checks=$((checks + 1))
    if [[ "$1" != "$2" ]]; then
        printf 'FAIL: expected %s, got %s\n' "$1" "$2" >&2
        failures=$((failures + 1))
    fi
}
preflight_platform() { printf 'windows'; }
preflight_execute() {
    printf 'EXECUTED %s\n' "$1"
    [[ "$1" != "${failing_gate:-}" ]]
}
preflight_changed_paths() { printf '%s\n' "$changed_paths"; return "$inspection_status"; }
run_case() {
    preflight_main "$@" > "$capture" 2>&1
    status=$?
    read_capture output "$capture"
}


# shellcheck source=scripts/ci-preflight.tests.dispatcher.sh
source "$root/scripts/ci-preflight.tests.dispatcher.sh"
# shellcheck source=scripts/ci-preflight.tests.classifier.sh
source "$root/scripts/ci-preflight.tests.classifier.sh"
# shellcheck source=scripts/ci-preflight.tests.gate_selection.sh
source "$root/scripts/ci-preflight.tests.gate_selection.sh"
# shellcheck source=scripts/ci-preflight.tests.real_executor.sh
source "$root/scripts/ci-preflight.tests.real_executor.sh"
# shellcheck source=scripts/ci-preflight.tests.ci_changed_files.sh
source "$root/scripts/ci-preflight.tests.ci_changed_files.sh"
# shellcheck source=scripts/ci-preflight.tests.local_adapter.sh
source "$root/scripts/ci-preflight.tests.local_adapter.sh"
# shellcheck source=scripts/ci-preflight.tests.workflow.sh
source "$root/scripts/ci-preflight.tests.workflow.sh"

printf 'ci-preflight.tests.sh: %s checks, %s failures\n' "$checks" "$failures"
[[ "$failures" -eq 0 ]]
