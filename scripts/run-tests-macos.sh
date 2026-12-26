#!/usr/bin/env bash
# run-tests-macos.sh - build and run the managed test suite on macOS. Nothing it builds is shipped.
#
# Builds the Release native library and the native parse demo into build/macos and runs the selection of
# scripts/run-tests-linux.sh against them: no UsnJournalSyntheticTests (Windows-only native plumbing) and no DumpFile
# tests, which write MFT dump files. --dump-file runs only the DumpFile tests instead. The TRX file lands in
# TestResults/macos/tests.trx, or TestResults/macos/dump-file.trx.
#
# Requires: cmake, ninja, the Xcode command line tools, dotnet 10 SDK.
set -eu
set -o pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="$ROOT/build/macos"

if [ "$(uname -s)" != Darwin ]; then
    echo "run-tests-macos.sh runs on macOS only" >&2
    exit 2
fi

test_filter='FullyQualifiedName!~UsnJournalSyntheticTests&TestCategory!=DumpFile'
report_name=tests.trx
if [ "${1:-}" = "--dump-file" ]; then
    test_filter='TestCategory=DumpFile'
    report_name=dump-file.trx
    shift
fi
if [ "$#" -gt 0 ]; then
    echo "unknown flag: $1" >&2
    exit 2
fi

cmake -S "$ROOT/MFTLibNative" -B "$BUILD_DIR" -G Ninja -DCMAKE_BUILD_TYPE=Release
cmake --build "$BUILD_DIR"
cmake -S "$ROOT/NativeParseDemo" -B "$BUILD_DIR/native-parse-demo" -G Ninja -DCMAKE_BUILD_TYPE=Release \
    "-DMFTLIB_NATIVE_LIBRARY=$BUILD_DIR/libMFTLibNative.dylib"
cmake --build "$BUILD_DIR/native-parse-demo"

dotnet restore "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" --locked-mode
MFTLIB_EXPECT_QUERY_TESTS=0 dotnet test "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" \
    -c Release \
    --no-restore \
    --blame-hang-timeout 10m \
    --filter "$test_filter" \
    --results-directory "$ROOT/TestResults/macos" \
    --logger "trx;LogFileName=$report_name" \
    --logger 'console;verbosity=minimal'
