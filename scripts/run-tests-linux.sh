#!/usr/bin/env bash
# run-tests-linux.sh - the Linux half of the pull request, main-push and merge-train test commands.
#
# Builds the Release native library into build/linux (or uses the CI cache's copy with --native-output-supplied) and
# runs one selection of the managed suite against it. Every selection leaves out UsnJournalSyntheticTests (Windows-only
# native plumbing, as scripts/coverage-linux.sh does) and the DumpFile tests, which write MFT dump files and run in the
# nightly coverage run. The TRX file lands in TestResults/linux/tests.trx.
#
# --selection core         the tests that behave alike on every operating system (scripts/run-tests-core.sh)
# --selection os-specific  the tests marked [TestCategory("OsSpecific")] (the Linux job)
# --selection all          both (the default)
# --coverage               collect managed coverage with coverlet into TestResults/linux/coverage.cobertura.xml. If
#                          collection fails after the tests pass, the run still passes and leaves no report, and
#                          tools/post_advisory_coverage.py reports coverage unavailable.
#
# Requires: cmake, ninja, g++, dotnet 10 SDK, and Python 3 with --coverage.
set -eu
set -o pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=scripts/build-linux.sh
source "$ROOT/scripts/build-linux.sh"

native_output_supplied=false
coverage=false
selection=all
while [ "$#" -gt 0 ]; do
    case "$1" in
        --native-output-supplied) native_output_supplied=true ;;
        --coverage) coverage=true ;;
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

results="$ROOT/TestResults/linux"
rm -f "$results/tests.trx" "$results/coverage.cobertura.xml"

build_linux_native "$native_output_supplied"
build_native_parse_demo "$BUILD_DIR" Release

coverage_arguments=(-p:CollectCoverage=false)
if [ "$coverage" = true ]; then
    # vstest kills a testhost 100 ms after the run ends, which can cut coverlet's exit-time hit-file flush short and
    # drop modules from the report (docs/development-coverage.md); extend the grace period.
    export VSTEST_TESTHOST_SHUTDOWN_TIMEOUT=120000
    coverage_arguments=(-p:CollectCoverage=true -p:CoverletOutputFormat=cobertura
        "-p:CoverletOutput=$results/coverage.cobertura.xml")
fi

dotnet restore "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" -p:MFTLibNativeLinuxFlavor=Release --locked-mode
test_status=0
MFTLIB_EXPECT_QUERY_TESTS=0 dotnet test "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" \
    -c Release \
    -p:MFTLibNativeLinuxFlavor=Release \
    --no-restore \
    --filter "${selection_filter}FullyQualifiedName!~UsnJournalSyntheticTests&TestCategory!=DumpFile" \
    "${coverage_arguments[@]}" \
    --results-directory "$results" \
    --logger 'trx;LogFileName=tests.trx' \
    --logger 'console;verbosity=minimal' || test_status=$?

if [ "$test_status" -ne 0 ] && [ "$coverage" = true ] &&
    "${PYTHON_COMMAND:-python3}" -B "$ROOT/tools/trx_outcomes.py" passed "$results/tests.trx"; then
    # VSTest writes the TRX file before coverlet generates its report, so only the collection failed.
    rm -f "$results/coverage.cobertura.xml"
    echo 'warning: coverage unavailable: dotnet test returned an error after every test passed.' >&2
    test_status=0
fi
exit "$test_status"
