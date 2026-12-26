#!/usr/bin/env bash
# Offline checks of scripts/run-tests-core.sh and scripts/run-tests-linux.sh with command doubles: which script and
# selection each operating system gets, the exact Linux filters and coverage arguments, and the coverage fallback.
# shellcheck disable=SC2016 # the command doubles expand their own variables when they run
set -uo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
fixture="$scratch/checkout"
commands="$scratch/commands"
mkdir -p "$fixture/scripts" "$fixture/tools" "$commands"
cp "$root/scripts/run-tests-core.sh" "$root/scripts/run-tests-linux.sh" "$root/scripts/build-linux.sh" "$fixture/scripts/"
cp "$root/tools/trx_outcomes.py" "$fixture/tools/"
export CALL_LOG="$scratch/calls"
# The coverage fallback reads its report with this host's real interpreter.
if [[ -z "${PYTHON_COMMAND:-}" ]]; then
    PYTHON_COMMAND="$(bash "$root/scripts/run-tests-core.sh" --host-environment | sed -n 's/^PYTHON_COMMAND=//p')"
fi
export PYTHON_COMMAND

checks=0
failures=0
assert_equal() {
    checks=$((checks + 1))
    if [[ "$1" != "$2" ]]; then
        printf 'FAIL: %s: expected [%s], got [%s]\n' "$3" "$1" "$2" >&2
        failures=$((failures + 1))
    fi
}
write_command() {
    { printf '#!/usr/bin/env bash\n'; cat; } > "$1"
    chmod +x "$1"
}

write_command "$commands/uname" <<< 'printf "%s\n" "$HOST_KERNEL"'
write_command "$commands/pwsh" <<< 'printf "pwsh %s\n" "$*" >> "$CALL_LOG"; exit "${PWSH_STATUS:-0}"'
write_command "$commands/cmake" <<< 'exit 0'
write_command "$commands/dotnet" <<'STUB'
[[ "$1" == test ]] || exit 0
printf 'timeout %s\n' "${VSTEST_TESTHOST_SHUTDOWN_TIMEOUT:-unset}" >> "$CALL_LOG"
results='' cobertura=''
while [[ $# -gt 0 ]]; do
    case "$1" in
        --filter) printf 'filter %s\n' "$2" >> "$CALL_LOG" ;;
        --results-directory) results="$2" ;;
        -p:CollectCoverage=*) printf '%s\n' "$1" >> "$CALL_LOG" ;;
        -p:CoverletOutput=*) cobertura="${1#*=}" ;;
    esac
    shift
done
[[ ! -e "$results/tests.trx" ]] || printf 'stale report\n' >> "$CALL_LOG"
mkdir -p "$results"
if [[ -n "${TRX_COUNTERS:-}" ]]; then
    printf '<TestRun><ResultSummary outcome="Completed"><Counters %s/></ResultSummary></TestRun>' "$TRX_COUNTERS" > "$results/tests.trx"
fi
if [[ -n "$cobertura" ]]; then printf '<coverage/>' > "$cobertura"; fi
exit "${TEST_STATUS:-0}"
STUB

# Runs a fixture script with the command doubles; sets status and calls.
run_script() {
    local script="$1"
    shift
    : > "$CALL_LOG"
    PATH="$commands:$PATH" bash "$fixture/scripts/$script" "$@" > "$scratch/output" 2>&1
    status=$?
    calls="$(< "$CALL_LOG")"
}

# Each kernel name selects one system and one results directory.
while read -r kernel system slug; do
    export HOST_KERNEL="$kernel"
    run_script run-tests-core.sh --describe-host
    assert_equal "system=$system"$'\n'"slug=$slug"$'\n'"results_directory=TestResults/$slug" "$(< "$scratch/output")" "$kernel host"
    run_script run-tests-core.sh --host-environment
    assert_equal 0 "$status" "$kernel environment"
    compiler_lines="$(grep -c '^CXX=g++$' "$scratch/output")"
    if [[ "$system" == Linux ]]; then assert_equal 1 "$compiler_lines" 'Linux compiler'; else assert_equal 0 "$compiler_lines" "$system compiler"; fi
done <<'KERNELS'
MINGW64_NT-10.0-26100 Windows windows
MSYS_NT-10.0-26100 Windows windows
Linux Linux linux
Darwin macOS macos
KERNELS
HOST_KERNEL=SunOS run_script run-tests-core.sh
assert_equal 2 "$status" 'an unknown system is refused'

# python3 is preferred; a python3 that does not run, as the Store stub on Windows, falls through to python.
export HOST_KERNEL=MINGW64_NT-10.0
write_command "$commands/python" <<< 'exit 0'
write_command "$commands/python3" <<< 'exit 49'
run_script run-tests-core.sh --host-environment
assert_equal 'PYTHON_COMMAND=python' "$(< "$scratch/output")" 'python without python3'
write_command "$commands/python3" <<< 'exit 0'
run_script run-tests-core.sh --host-environment
assert_equal 'PYTHON_COMMAND=python3' "$(< "$scratch/output")" 'python3 first'
rm "$commands/python" "$commands/python3"

run_script run-tests-core.sh
assert_equal 'pwsh -NoProfile -File scripts/run-tests.ps1 -Selection Core -NoCoverage' "$calls" 'Windows without coverage'
PWSH_STATUS=7 run_script run-tests-core.sh --coverage --native-output-supplied
assert_equal 'pwsh -NoProfile -File scripts/run-tests.ps1 -Selection Core -NativeOutputSupplied' "$calls" 'Windows with coverage'
assert_equal 7 "$status" 'the Windows exit code is returned'
run_script run-tests-core.sh --bogus
assert_equal 2 "$status" 'an unknown flag is refused'

export HOST_KERNEL=Darwin
run_script run-tests-core.sh
assert_equal 1 "$status" 'macOS without its script fails'
assert_equal 'The core cannot run on macOS: scripts/run-tests-macos.sh does not exist in this checkout.' "$(< "$scratch/output")" 'macOS message'
printf 'printf "macos %%s\\n" "$*" >> "$CALL_LOG"\n' > "$fixture/scripts/run-tests-macos.sh"
run_script run-tests-core.sh --coverage
assert_equal 'macos --selection core --coverage' "$calls" 'macOS delegation'

export HOST_KERNEL=Linux
exclusions='FullyQualifiedName!~UsnJournalSyntheticTests&TestCategory!=DumpFile'
run_script run-tests-core.sh
assert_equal 0 "$status" 'Linux core'
assert_equal $'timeout unset\nfilter TestCategory!=OsSpecific&'"$exclusions"$'\n-p:CollectCoverage=false' "$calls" 'Linux core selection'
run_script run-tests-linux.sh --selection os-specific
assert_equal $'timeout unset\nfilter TestCategory=OsSpecific&'"$exclusions"$'\n-p:CollectCoverage=false' "$calls" 'Linux operating-system selection'
run_script run-tests-linux.sh
assert_equal $'timeout unset\nfilter '"$exclusions"$'\n-p:CollectCoverage=false' "$calls" 'Linux default selection'
for arguments in '--selection' '--selection other' '--bogus'; do
    read -r -a vector <<< "$arguments"
    run_script run-tests-linux.sh "${vector[@]}"
    assert_equal 2 "$status" "run-tests-linux.sh $arguments"
done

report="$fixture/TestResults/linux/coverage.cobertura.xml"
# Runs the Linux core with coverage and checks the exit code and whether a report is left.
check_coverage_case() {
    local label="$1" test_status="$2" counters="$3" expected_status="$4" expected_report="$5" report_state=absent
    TEST_STATUS="$test_status" TRX_COUNTERS="$counters" run_script run-tests-core.sh --coverage --native-output-supplied
    if [[ -e "$report" ]]; then report_state=present; fi
    assert_equal "$expected_status" "$status" "$label exit code"
    assert_equal "$expected_report" "$report_state" "$label report"
    assert_equal $'timeout 120000\nfilter TestCategory!=OsSpecific&'"$exclusions"$'\n-p:CollectCoverage=true' "$calls" "$label arguments"
}
check_coverage_case 'passing run' 0 'passed="2" executed="2" failed="0"' 0 present
check_coverage_case 'failed collection after passing tests' 1 'passed="2" executed="2" failed="0"' 0 absent
check_coverage_case 'failed test' 1 'passed="1" executed="2" failed="1"' 1 present
check_coverage_case 'no report from this run' 3 '' 3 present

printf 'run-tests-core.tests.sh: %s checks, %s failures\n' "$checks" "$failures"
[[ "$failures" -eq 0 ]]
