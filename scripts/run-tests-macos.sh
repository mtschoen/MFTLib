#!/usr/bin/env bash
# run-tests-macos.sh - build and run the managed test suite on macOS. Nothing it builds is shipped.
#
# Builds the Release native library and the native parse demo into build/macos (or uses the library already there with
# --native-output-supplied) and runs one selection of the managed suite against them. Every selection leaves out
# UsnJournalSyntheticTests (Windows-only native plumbing) and the DumpFile tests, which write MFT dump files. The TRX
# file lands in TestResults/macos/tests.trx, or TestResults/macos/dump-file.trx.
#
# --selection core         the tests that behave alike on every operating system (scripts/run-tests-core.sh)
# --selection os-specific  the tests marked [TestCategory("OsSpecific")]
# --selection all          both (the default)
# --coverage               collect managed coverage with coverlet into TestResults/macos/coverage.cobertura.xml. If
#                          collection fails after the tests pass, the run still passes and leaves no report, and
#                          tools/post_advisory_coverage.py reports coverage unavailable.
# --dump-file              run only the DumpFile tests of the selection
#
# Requires: cmake, ninja, the Xcode command line tools, dotnet 10 SDK, and Python 3 with --coverage.
set -eu
set -o pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="$ROOT/build/macos"
LIBRARY="$BUILD_DIR/libMFTLibNative.dylib"

if [ "$(uname -s)" != Darwin ]; then
    echo "run-tests-macos.sh runs on macOS only" >&2
    exit 2
fi

native_output_supplied=false
coverage=false
dump_file=false
selection=all
while [ "$#" -gt 0 ]; do
    case "$1" in
        --native-output-supplied) native_output_supplied=true ;;
        --coverage) coverage=true ;;
        --dump-file) dump_file=true ;;
        --selection)
            selection="${2:-}"
            shift ;;
        *)
            echo "unknown flag: $1" >&2
            exit 2 ;;
    esac
    [ "$#" -eq 0 ] || shift
done
case "$selection" in
    all) selection_filter='' ;;
    core) selection_filter='TestCategory!=OsSpecific&' ;;
    os-specific) selection_filter='TestCategory=OsSpecific&' ;;
    *)
        echo "--selection takes core, os-specific or all, not '$selection'" >&2
        exit 2 ;;
esac

test_filter="${selection_filter}FullyQualifiedName!~UsnJournalSyntheticTests&TestCategory!=DumpFile"
report_name=tests.trx
if [ "$dump_file" = true ]; then
    test_filter="${selection_filter}TestCategory=DumpFile"
    report_name=dump-file.trx
fi

results="$ROOT/TestResults/macos"
rm -f "$results/$report_name" "$results/coverage.cobertura.xml"

if [ "$native_output_supplied" = true ] && [ -s "$LIBRARY" ]; then
    echo "Using the supplied native output in $BUILD_DIR; skipping the native build."
else
    if [ "$native_output_supplied" = true ]; then
        echo "Supplied native output is missing or empty; building natively."
    fi
    cmake -S "$ROOT/MFTLibNative" -B "$BUILD_DIR" -G Ninja -DCMAKE_BUILD_TYPE=Release
    cmake --build "$BUILD_DIR"
fi
cmake -S "$ROOT/NativeParseDemo" -B "$BUILD_DIR/native-parse-demo" -G Ninja -DCMAKE_BUILD_TYPE=Release \
    "-DMFTLIB_NATIVE_LIBRARY=$LIBRARY"
cmake --build "$BUILD_DIR/native-parse-demo"

coverage_arguments=(-p:CollectCoverage=false)
if [ "$coverage" = true ]; then
    # vstest kills a testhost 100 ms after the run ends, which can cut coverlet's exit-time hit-file flush short and
    # drop modules from the report (docs/development-coverage.md); extend the grace period.
    export VSTEST_TESTHOST_SHUTDOWN_TIMEOUT=120000
    coverage_arguments=(-p:CollectCoverage=true -p:CoverletOutputFormat=cobertura
        "-p:CoverletOutput=$results/coverage.cobertura.xml")
fi

dotnet restore "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" --locked-mode
test_status=0
MFTLIB_EXPECT_QUERY_TESTS=0 dotnet test "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" \
    -c Release \
    --no-restore \
    --blame-hang-timeout 10m \
    --filter "$test_filter" \
    "${coverage_arguments[@]}" \
    --results-directory "$results" \
    --logger "trx;LogFileName=$report_name" \
    --logger 'console;verbosity=minimal' || test_status=$?

if [ "$test_status" -ne 0 ] && [ "$coverage" = true ] &&
    "${PYTHON_COMMAND:-python3}" -B "$ROOT/tools/trx_outcomes.py" passed "$results/$report_name"; then
    # VSTest writes the TRX file before coverlet generates its report, so only the collection failed.
    rm -f "$results/coverage.cobertura.xml"
    echo 'warning: coverage unavailable: dotnet test returned an error after every test passed.' >&2
    test_status=0
fi
exit "$test_status"
