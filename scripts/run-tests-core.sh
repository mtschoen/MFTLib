#!/usr/bin/env bash
# run-tests-core.sh - build the native library with the host's toolchain and run the core test selection (every test
# that behaves alike on Windows, Linux and macOS) on whichever of the three this host is.
#
# --coverage                collect advisory managed coverage (Cobertura beside the TRX file)
# --native-output-supplied  CI restored the Release native output from its cache
# --describe-host           only print system, slug and results_directory as name=value lines (GitHub step outputs)
# --host-environment        only print PYTHON_COMMAND, and CXX on Linux, as name=value lines (GITHUB_ENV)
#
# The TRX file and the Cobertura report land in the printed results directory, TestResults/<slug>.
set -eu
set -o pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

case "$(uname -s)" in
    MINGW* | MSYS* | CYGWIN*) system=Windows slug=windows ;;
    Linux*) system=Linux slug=linux ;;
    Darwin*) system=macOS slug=macos ;;
    *)
        echo "run-tests-core.sh does not know this operating system: $(uname -s)" >&2
        exit 2 ;;
esac

# Windows runners provide python and no python3; the launch check also rejects the Store's python3 stub.
find_python() {
    local interpreter
    for interpreter in python3 python; do
        if "$interpreter" -c 'import sys; sys.exit(sys.version_info < (3,))' > /dev/null 2>&1; then
            printf '%s\n' "$interpreter"
            return 0
        fi
    done
    echo 'No Python 3 interpreter on PATH.' >&2
    return 1
}

coverage=false
native_output_supplied=false
for argument in "$@"; do
    case "$argument" in
        --describe-host)
            printf 'system=%s\nslug=%s\nresults_directory=TestResults/%s\n' "$system" "$slug" "$slug"
            exit 0 ;;
        --host-environment)
            python_command="$(find_python)"
            printf 'PYTHON_COMMAND=%s\n' "$python_command"
            # scripts/native-build-cache-key.sh computes a Linux key only for the g++ toolchain.
            if [ "$system" = Linux ]; then printf 'CXX=g++\n'; fi
            exit 0 ;;
        --coverage) coverage=true ;;
        --native-output-supplied) native_output_supplied=true ;;
        *)
            echo "unknown flag: $argument" >&2
            exit 2 ;;
    esac
done

if [ "$system" = Windows ]; then
    arguments=(-Selection Core)
    if [ "$native_output_supplied" = true ]; then arguments+=(-NativeOutputSupplied); fi
    if [ "$coverage" = false ]; then arguments+=(-NoCoverage); fi
    exec pwsh -NoProfile -File scripts/run-tests.ps1 "${arguments[@]}"
fi

script="scripts/run-tests-$slug.sh"
if [ ! -f "$script" ]; then
    echo "The core cannot run on $system: $script does not exist in this checkout." >&2
    exit 1
fi
arguments=(--selection core)
if [ "$native_output_supplied" = true ]; then arguments+=(--native-output-supplied); fi
if [ "$coverage" = true ]; then arguments+=(--coverage); fi
exec bash "$script" "${arguments[@]}"
