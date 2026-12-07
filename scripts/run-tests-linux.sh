#!/usr/bin/env bash
# run-tests-linux.sh - the pull request, main-push and merge-train test command on Linux.
#
# Builds the Release native library into build/linux (or uses the CI cache's copy with --native-output-supplied) and
# runs the managed suite against it without coverlet or gcov. It leaves out UsnJournalSyntheticTests (Windows-only
# native plumbing, as scripts/coverage-linux.sh does) and the DumpFile tests, which write MFT dump files and run in the
# nightly coverage run. The TRX file lands in TestResults/linux/tests.trx.
#
# Requires: cmake, ninja, g++, dotnet 10 SDK.
set -eu
set -o pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=scripts/build-linux.sh
source "$ROOT/scripts/build-linux.sh"

native_output_supplied=false
if [ "${1:-}" = "--native-output-supplied" ]; then
    native_output_supplied=true
    shift
fi
if [ "$#" -gt 0 ]; then
    echo "unknown flag: $1" >&2
    exit 2
fi

build_linux_native "$native_output_supplied"
build_native_parse_demo "$BUILD_DIR" Release

dotnet restore "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" -p:MFTLibNativeLinuxFlavor=Release --locked-mode
MFTLIB_EXPECT_QUERY_TESTS=0 dotnet test "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" \
    -c Release \
    -p:MFTLibNativeLinuxFlavor=Release \
    --no-restore \
    --filter 'FullyQualifiedName!~UsnJournalSyntheticTests&TestCategory!=DumpFile' \
    --results-directory "$ROOT/TestResults/linux" \
    --logger 'trx;LogFileName=tests.trx' \
    --logger 'console;verbosity=minimal'
