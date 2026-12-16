#!/usr/bin/env bash
# coverage-linux.sh  -  build with --coverage, run native + managed tests, produce reports.
#
# Outputs:
#   coverage-report/managed.trx             -  managed test results (Counters element has the totals)
#   coverage-report/commit.txt              -  tested commit SHA
#   coverage-report/checkout-root.txt       -  checkout directory the coverage documents are under
#   coverage-report/index.html              -  native (gcovr) HTML
#   coverage-report/summary.txt             -  native text summary
#   coverage-report/managed/coverage.cobertura.xml   -  managed (coverlet) cobertura
#
# The native line coverage comes from the managed suite: there is no native test program.
#
# Requires: cmake, ninja, g++ (with gcov), gcovr, dotnet 10 SDK and Python 3.
set -eu
set -o pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=scripts/build-linux.sh
source "$ROOT/scripts/build-linux.sh"
# build-linux.sh points BUILD_DIR at the Release directory; this script builds into its own.
BUILD_DIR="$ROOT/build/linux-coverage"
REPORT_DIR="$ROOT/coverage-report"
MANAGED_REPORT_DIR="$REPORT_DIR/managed"

coverage_linux_notes_complete() {
    local inputs object found=false
    inputs="$(ninja -C "$BUILD_DIR" -t inputs libMFTLibNative.so)" || return 1
    while IFS= read -r object; do
        [[ "$object" == *.o ]] || continue
        [[ -s "$BUILD_DIR/${object%.o}.gcno" ]] || return 1
        found=true
    done <<< "$inputs"
    [[ "$found" == true ]]
}

# --native-output-supplied: CI restored build/linux-coverage (libMFTLibNative.so, CMake state and the .gcno notes) from
# the native build cache at this same workspace path. Skip only the native configure and build, and only when the
# restored directory is complete; otherwise build as usual.
coverage_linux_native() {
    local supplied="$1"
    if [ "$supplied" = true ] &&
        [ -s "$BUILD_DIR/libMFTLibNative.so" ] &&
        [ -s "$BUILD_DIR/CMakeCache.txt" ] && coverage_linux_notes_complete; then
        echo "==> [native] using the supplied build directory; skipping configure and build"
    else
        if [[ "$supplied" = true || "${GITHUB_ACTIONS:-}" = true ]]; then
            # Even a failed restore can leave up-to-date objects without their gcov notes.
            echo "==> [native] no complete cache hit; rebuilding the coverage directory from scratch"
            rm -rf -- "$BUILD_DIR"
        fi
        echo "==> [native] configuring (Debug + coverage)"
        cmake -S "$ROOT/MFTLibNative" -B "$BUILD_DIR" -G Ninja \
            -DCMAKE_BUILD_TYPE=Debug \
            -DMFTLIB_ENABLE_COVERAGE=ON \
            >/dev/null

        echo "==> [native] building"
        cmake --build "$BUILD_DIR"
    fi

    echo "==> [native] clearing previous gcda data"
    find "$BUILD_DIR" -name '*.gcda' -delete
}

coverage_linux_query_instrumentation() {
    local flavor="${1:-Coverage}" configuration=Debug
    local native="$BUILD_DIR/libMFTLibNative.so"
    if [[ "$flavor" == Release ]]; then
        configuration=Release
        native="$ROOT/build/linux/libMFTLibNative.so"
    fi
    local trx="$REPORT_DIR/query-instrumentation.trx"
    local artifacts="${MFTLibSmokeArtifactsDirectory:-$ROOT/artifacts}"
    [[ "$artifacts" == /* ]] || artifacts="$ROOT/$artifacts"
    local project copied expected_hash actual_hash
    rm -f "$trx"
    [[ -s "$native" ]] || { echo "error: Linux $flavor native library not found: $native" >&2; return 1; }
    mkdir -p "$REPORT_DIR"

    dotnet restore "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" \
        --locked-mode \
        -p:QueryTestInstrumentation=true \
        "-p:Configuration=$configuration" \
        "-p:MFTLibNativeLinuxFlavor=$flavor"
    MFTLIB_EXPECT_QUERY_TESTS=1 dotnet test "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" \
        --no-restore \
        -p:QueryTestInstrumentation=true \
        "-p:Configuration=$configuration" \
        "-p:MFTLibNativeLinuxFlavor=$flavor" \
        -p:CollectCoverage=false \
        --filter 'TestCategory=QueryInstrumentation' \
        --results-directory "$REPORT_DIR" \
        --logger 'trx;LogFileName=query-instrumentation.trx'

    artifacts=$(realpath -ms -- "$artifacts")
    expected_hash=$(sha256sum "$native")
    expected_hash=${expected_hash%% *}
    for project in MFTLib MFTLib.Tests; do
        copied="$artifacts/query-tests/$project/bin/$configuration/net10.0/libMFTLibNative.so"
        [[ -s "$copied" ]] || { echo "error: copied Linux native library not found: $copied" >&2; return 1; }
        actual_hash=$(sha256sum "$copied")
        actual_hash=${actual_hash%% *}
        [[ "$actual_hash" == "$expected_hash" ]] || { echo "error: SHA-256 mismatch for $copied" >&2; return 1; }
    done

    python3 - "$trx" <<'PY'
import sys
import xml.etree.ElementTree as ET

path = sys.argv[1]
try:
    root = ET.parse(path).getroot()
except (OSError, ET.ParseError) as error:
    raise SystemExit(f"Malformed query instrumentation TRX '{path}': {error}")
if root.tag.rsplit('}', 1)[-1] != 'TestRun':
    raise SystemExit(f"Malformed query instrumentation TRX '{path}': root element must be TestRun")
counters = [node for node in root if node.tag.rsplit('}', 1)[-1] == 'ResultSummary']
counters = [child for summary in counters for child in summary if child.tag.rsplit('}', 1)[-1] == 'Counters']
if len(counters) != 1:
    raise SystemExit(f"Malformed query instrumentation TRX '{path}': expected one Counters element")
values = {}
for name in ('total', 'passed', 'failed', 'notExecuted'):
    raw = counters[0].get(name, '')
    if not raw.isdecimal():
        raise SystemExit(f"Malformed query instrumentation TRX '{path}': invalid '{name}' counter '{raw}'")
    values[name] = int(raw)
results = next((node for node in root if node.tag.rsplit('}', 1)[-1] == 'Results'), None)
not_executed = 0 if results is None else sum(
    node.get('outcome', '').lower() == 'notexecuted' for node in results
)
if values['failed'] or values['notExecuted'] or not_executed or values['total'] != values['passed'] or values['passed'] < 23:
    raise SystemExit(f"Query instrumentation TRX failed validation: {values}, NotExecuted outcomes={not_executed}")
print(f"Query instrumentation tests passed (Linux): {values['passed']}/{values['total']} passed, 0 failed, 0 skipped.")
PY
}

if [[ "${BASH_SOURCE[0]}" != "$0" ]]; then
    return 0
fi

if [[ "${1:-}" == "--query-instrumentation-only" ]]; then
    shift
    flavor=Coverage
    if [[ "${1:-}" == "--release-native" ]]; then
        flavor=Release
        shift
    fi
    [[ "$#" -eq 0 ]] || { echo "unknown flag: $1" >&2; exit 2; }
    coverage_linux_query_instrumentation "$flavor"
    exit
fi

# Any failure, including a missing prerequisite or a failed build, must not leave stale evidence behind.
rm -f "$REPORT_DIR/managed.trx" "$REPORT_DIR/query-instrumentation.trx" "$REPORT_DIR/commit.txt" "$REPORT_DIR/checkout-root.txt" "$MANAGED_REPORT_DIR/test-results/managed.trx"

NATIVE_OUTPUT_SUPPLIED=false
if [ "${1:-}" = "--native-output-supplied" ]; then
    NATIVE_OUTPUT_SUPPLIED=true
    shift
fi
if [ "$#" -gt 0 ]; then
    echo "unknown flag: $1" >&2
    exit 2
fi

GCOVR="${GCOVR:-gcovr}"
if ! command -v "$GCOVR" >/dev/null 2>&1; then
    if [ -x "$HOME/.local/bin/gcovr" ]; then
        GCOVR="$HOME/.local/bin/gcovr"
    else
        echo "error: gcovr not found. Install with: pip install --user gcovr" >&2
        exit 1
    fi
fi

# --- Native build ---------------------------------------------------------------

coverage_linux_native "$NATIVE_OUTPUT_SUPPLIED"
build_native_parse_demo "$BUILD_DIR" Debug

mkdir -p "$REPORT_DIR"

# --- Managed tests + coverlet -------------------------------------------------

mkdir -p "$MANAGED_REPORT_DIR"

# UsnJournalSyntheticTests is the only class left out on Linux: its subject is usn_journal.cpp, the
# Win32 DeviceIoControl, OVERLAPPED, event and CancelIoEx plumbing that is compiled only on Windows,
# so libMFTLibNative.so has neither the USN exports nor the USN test hooks it P/Invokes.
# Coverlet only writes output when the run is green, so failing tests must be filtered.
FILTER='FullyQualifiedName!~UsnJournalSyntheticTests'

echo
echo "==> [managed] locked restore"
dotnet restore "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" \
    -p:MFTLibNativeLinuxFlavor=Coverage \
    --locked-mode

echo
echo "==> [managed] dotnet test with coverlet"
# vstest kills a testhost 100 ms after the run ends, which can cut coverlet's exit-time hit-file
# flush short and drop modules from the report; extend the grace period.
export VSTEST_TESTHOST_SHUTDOWN_TIMEOUT=120000
export MFTLIB_EXPECT_QUERY_TESTS=0
dotnet test "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" \
    -c Release \
    -p:MFTLibNativeLinuxFlavor=Coverage \
    --no-restore \
    --filter "$FILTER" \
    --blame-hang-timeout 15m \
    --results-directory "$MANAGED_REPORT_DIR/test-results" \
    --logger 'trx;LogFileName=managed.trx' \
    --logger "console;verbosity=minimal" \
    /p:CollectCoverage=true \
    /p:CoverletOutput="$MANAGED_REPORT_DIR/coverage" \
    /p:CoverletOutputFormat=json%2Ccobertura

# Summary evidence for the CI artifact: the TRX file (its Counters element carries the totals) and the commit.
cp "$MANAGED_REPORT_DIR/test-results/managed.trx" "$REPORT_DIR/managed.trx"
if ! commit_sha=$(git -C "$ROOT" rev-parse HEAD); then
    echo "error: git rev-parse HEAD failed" >&2
    exit 1
fi
printf '%s\n' "$commit_sha" > "$REPORT_DIR/commit.txt"
# The checkout root the coverlet documents are under (tools/combine_coverage.py reads it beside commit.txt).
printf '%s\n' "$ROOT" > "$REPORT_DIR/checkout-root.txt"

# --- Native coverage report ---------------------------------------------------

# gcovr's --gcov-ignore-parse-errors workaround for a known gcc bug with
# multithreaded coverage data: https://gcc.gnu.org/bugzilla/show_bug.cgi?id=68080
# --exclude-throw-branches drops the exception-unwind edge GCC adds to every call that may throw, so the branch
# figure counts the control flow the source spells; catch bodies stay counted by line, function and branch.
GCOVR_ARGS=(
    -r "$ROOT/MFTLibNative"
    --object-directory "$BUILD_DIR"
    --filter "MFTLibNative/"
    --gcov-ignore-parse-errors=negative_hits.warn_once_per_file
    --exclude-throw-branches
)

echo
echo "==> [native] coverage summary"
"$GCOVR" "${GCOVR_ARGS[@]}" --print-summary 2>/dev/null | tee "$REPORT_DIR/summary.txt"

echo
echo "==> [native] generating HTML report"
"$GCOVR" "${GCOVR_ARGS[@]}" \
    --html-details "$REPORT_DIR/index.html" \
    >/dev/null 2>&1

# --- Managed coverage summary (parse cobertura XML) ---------------------------

if [ -f "$MANAGED_REPORT_DIR/coverage.cobertura.xml" ]; then
    echo
    echo "==> [managed] coverage summary"
    python3 - <<EOF
import xml.etree.ElementTree as ET
t = ET.parse("$MANAGED_REPORT_DIR/coverage.cobertura.xml").getroot()
lr = float(t.get("line-rate")) * 100
br = float(t.get("branch-rate")) * 100
print(f'lines:    {lr:.2f}% ({t.get("lines-covered")}/{t.get("lines-valid")})')
print(f'branches: {br:.2f}% ({t.get("branches-covered")}/{t.get("branches-valid")})')
EOF
fi

# --- Final summary ------------------------------------------------------------

echo
echo "==================================================================="
echo "Reports:"
echo "  Native HTML:       $REPORT_DIR/index.html"
echo "  Native summary:    $REPORT_DIR/summary.txt"
echo "  Managed cobertura: $MANAGED_REPORT_DIR/coverage.cobertura.xml"
echo "==================================================================="
