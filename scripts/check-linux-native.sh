#!/usr/bin/env bash
# check-linux-native.sh <libMFTLibNative.so>  -  acceptance checks for the library the package ships.
#
# Fails unless the library is a 64-bit x86-64 ELF shared object built without coverage
# instrumentation, carries no RPATH or RUNPATH, and exports the native entry points the managed
# sources call. Prints the glibc and libstdc++ symbol versions it requires; those measured
# versions are the floor the package README states.
set -eu
set -o pipefail

if [ "$#" -ne 1 ]; then
    echo "usage: check-linux-native.sh <libMFTLibNative.so>" >&2
    exit 2
fi

LIBRARY="$1"
if [ ! -f "$LIBRARY" ]; then
    echo "error: library not found: $LIBRARY" >&2
    exit 1
fi

HEADER="$(readelf -h "$LIBRARY")"
DESCRIPTION="$(grep -E '^ *(Class|Type|Machine):' <<<"$HEADER" | sed -E 's/^ *//; s/ +/ /g' | paste -sd ';' -)"
if ! grep -Eq '^ *Class: +ELF64$' <<<"$HEADER" || ! grep -Eq '^ *Type: +DYN' <<<"$HEADER" ||
   ! grep -Eq '^ *Machine: +Advanced Micro Devices X86-64$' <<<"$HEADER"; then
    echo "error: not an x86-64 ELF shared object: $DESCRIPTION" >&2
    exit 1
fi

SYMBOLS="$(nm -D "$LIBRARY")"
if grep -q '__gcov' <<<"$SYMBOLS"; then
    echo "error: the library is coverage instrumented (nm -D shows __gcov symbols)." >&2
    exit 1
fi

if readelf -d "$LIBRARY" | grep -Eq '\((RPATH|RUNPATH)\)'; then
    echo "error: the library carries an RPATH or RUNPATH." >&2
    readelf -d "$LIBRARY" | grep -E '\((RPATH|RUNPATH)\)' >&2
    exit 1
fi

INTEROP="$(cd "$(dirname "${BASH_SOURCE[0]}")/../MFTLib/NativeInterop" && pwd)"
# Windows-only imports carry [WindowsOnlyLibraryImport]. Cross-platform declarations spell out EntryPoint.
IMPORTS="$(awk '
    { sub(/\r$/, "") }
    FNR == 1 { windows_only = 0 }
    /^[[:space:]]*\[WindowsOnlyLibraryImport\]/ { windows_only = 1; next }
    /\[LibraryImport\(LibraryName, EntryPoint = "/ {
        if (!windows_only) {
            line = $0
            sub(/.*EntryPoint = "/, "", line)
            sub(/".*/, "", line)
            print line
        }
        windows_only = 0
        next
    }
    !/^[[:space:]]*\[/ { windows_only = 0 }
' "$INTEROP"/MFTLibNative*.cs)"
if [ -z "$IMPORTS" ]; then
    echo "error: no cross-platform MFTLibNative imports found in $INTEROP." >&2
    exit 1
fi
EXPORTS="$(awk '$2 == "T" { print $3 }' <<<"$SYMBOLS")"
while IFS= read -r entry; do
    if ! grep -Fxq "$entry" <<<"$EXPORTS"; then
        echo "error: the library does not export $entry." >&2
        exit 1
    fi
done <<<"$IMPORTS"

# The highest version of each versioned symbol family the library imports.
highest_version() {
    local prefix="$1"
    objdump -T "$LIBRARY" | grep -Eo "${prefix}_[0-9][0-9.]*" | sed "s/^${prefix}_//" | sort -uV | tail -n 1
}

GLIBC="$(highest_version GLIBC)"
GLIBCXX="$(highest_version GLIBCXX)"
if [ -z "$GLIBC" ] || [ -z "$GLIBCXX" ]; then
    echo "error: could not measure the GLIBC and GLIBCXX symbol versions." >&2
    exit 1
fi

echo "library: $LIBRARY"
echo "file: $DESCRIPTION"
echo "glibc: $GLIBC"
echo "glibcxx: $GLIBCXX"
echo "check-linux-native: passed"
