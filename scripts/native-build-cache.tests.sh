#!/usr/bin/env bash
# Regression test for the CI native build cache: pins the key input list, proves each input and flavor changes the
# key, checks the compiler's own dependency list for a native input outside the key, and exercises the
# "native output supplied" input of the Linux build scripts against stubbed tools.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=native-build-cache-key.sh
source "$root/scripts/native-build-cache-key.sh"

scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT

fail() { printf 'FAIL: %s\n' "$1" >&2; exit 1; }
assert_equal() { [[ "$1" == "$2" ]] || fail "$3: expected [$1], got [$2]"; }
assert_differs() { [[ "$1" != "$2" ]] || fail "$3: values should differ ($1)"; }

read_capture() {
    local -n captured="$1"
    [[ -r "$2" ]] || fail "cannot read capture: $2"
    IFS= read -r -d '' captured < "$2" || :
    while [[ $captured == *$'\n' ]]; do captured=${captured%$'\n'}; done
}

capture_key() {
    local destination="$1"
    shift
    native_cache_key "$@" > "$scratch/capture" || fail 'native_cache_key failed'
    read_capture "$destination" "$scratch/capture"
}

capture_main_key() {
    local destination="$1"
    shift
    native_cache_key_main "$@" > "$scratch/capture" || fail 'native_cache_key_main failed'
    read_capture "$destination" "$scratch/capture"
}

# 1. The key input list is pinned. A new native input outside this list must be added here and in the key script.
expected_files='Directory.Build.props
Directory.Build.targets
MFTLibNative.Linux.props
scripts/build-linux.sh
scripts/build-windows.ps1
scripts/coverage-linux.sh
scripts/native-build-cache-key.sh
scripts/windows-tools.ps1'
actual_files='' actual_flavors=''
native_cache_key_files > "$scratch/capture"
read_capture actual_files "$scratch/capture"
native_cache_key_flavors > "$scratch/capture"
read_capture actual_flavors "$scratch/capture"
assert_equal "$expected_files" "$actual_files" 'key input files'
assert_equal 'windows-release
windows-debug
linux-coverage
linux-release' "$actual_flavors" 'key flavors'
mapfile -t key_files <<< "$actual_files"
git -C "$root" ls-files --error-unmatch -- "${key_files[@]}" > /dev/null || fail 'a key input is not tracked'

# 2. Every workflow use of the native cache action names a known flavor.
while IFS= read -r flavor; do
    [[ $'\n'"$actual_flavors"$'\n' == *$'\n'"$flavor"$'\n'* ]] || fail "workflow names unknown flavor $flavor"
done < <(tr -d '\r' < "$root/.gitea/workflows/test.yml" | sed -n 's/^ *flavor: \([a-z-]*\)$/\1/p')

# 3. On Linux, the preprocessor's dependency list shows no source reads a file outside MFTLibNative/. Headers that do
#    not exist on this host (windows.h) are ignored; this does not inspect Windows-only includes.
check_dependency_rule() {
    local native_dir="$1" rule="$2" dependency resolved
    local -a dependencies
    rule=${rule//$'\\\n'/ }
    # Accept plain Make words only. An escaped name must not become two apparently missing headers.
    if [[ $rule != 'native: '* || $rule == *\\* || $rule == *'$'* || $rule == *$'\n'* ]]; then
        printf 'Unsupported dependency rule: %s\n' "$rule" >&2
        return 1
    fi
    read -ra dependencies <<< "${rule#native:}"
    for dependency in "${dependencies[@]}"; do
        [[ -f "$dependency" ]] || continue
        resolved="$(realpath -- "$dependency")" || return 1
        [[ "$resolved" == "$native_dir/"* ]] || { printf 'outside the key: %s\n' "$resolved" >&2; return 1; }
    done
}

check_native_dependencies() (
    local source rule
    cd "$1" || return 1
    git ls-files -z -- 'MFTLibNative/*.cpp' > "$scratch/sources" || return 1
    while IFS= read -r -d '' source; do
        rule=$(g++ -std=c++17 -DAISLOP_TU_FRAGMENT -DAISLOP_TU_FRAGMENT_INLINE_CLASSIFY -DAISLOP_TU_FRAGMENT_SYNTHETIC -MM -MG \
            -MT native -I MFTLibNative "$source") || return 1
        check_dependency_rule "$PWD/MFTLibNative" "$rule" || return 1
    done < "$scratch/sources"
)

# Use each translation unit's configured command, including target and per-source options.
check_configured_dependencies() (
    local native_dir="$1/MFTLibNative" build_dir="$2" directory command rule
    shift 2
    CXX=g++ cmake -S "$native_dir" -B "$build_dir" -G Ninja -DCMAKE_EXPORT_COMPILE_COMMANDS=ON "$@" >/dev/null || return 1
    jq -ej '.[] | .directory, "\u0000", .command, "\u0000"' "$build_dir/compile_commands.json" > "$build_dir/commands" || return 1
    while IFS= read -r -d '' directory && IFS= read -r -d '' command; do
        cd "$directory" || return 1
        rule=$(sh -c "$command -MM -MT native -MF -") || return 1
        check_dependency_rule "$native_dir" "$rule" || return 1
    done < "$build_dir/commands"
)
for description in MFTLibNative/MFTLibNative.vcxproj MFTLibNative/CMakeLists.txt; do
    if grep -qF -e '../' -e "..\\" "$root/$description"; then fail "$description reaches outside MFTLibNative/"; fi
done
if command -v g++ > /dev/null; then
    check_native_dependencies "$root" || fail 'Linux native dependency check failed'
    if [[ $OSTYPE == linux* ]]; then
        check_configured_dependencies "$root" "$scratch/release-deps" -DCMAKE_BUILD_TYPE=Release
        check_configured_dependencies "$root" "$scratch/coverage-deps" -DCMAKE_BUILD_TYPE=Debug -DMFTLIB_ENABLE_COVERAGE=ON
    fi
    if (g++() { return 11; }; check_native_dependencies "$root") > /dev/null 2>&1; then
        fail 'failed Linux preprocessing must fail the dependency check'
    fi
else
    printf 'SKIP compiler dependency list: g++ is not installed on this host.\n'
fi

# 4. One real HEAD supplies the native tree and all external blobs.
fixture="$scratch/fixture"
mkdir -p "$fixture/MFTLibNative" "$fixture/scripts"
for path in "${key_files[@]}"; do printf '%s\n' "$path" > "$fixture/$path"; done
printf 'int main() {}\n' > "$fixture/MFTLibNative/source.cpp"
git -C "$fixture" init -q
git -C "$fixture" add -A
git -C "$fixture" -c user.name=test -c user.email=test@example.invalid commit -q -m fixture
if command -v g++ > /dev/null; then
    touch "$fixture/review check.h"
    printf '#include "../review check.h"\n' > "$fixture/MFTLibNative/source.cpp"
    if check_native_dependencies "$fixture"; then fail 'out-of-key header with a space was accepted'; fi
    git -C "$fixture" restore MFTLibNative/source.cpp
    rm "$fixture/review check.h"
    if [[ $OSTYPE == linux* ]]; then
        printf '%s\n' 'cmake_minimum_required(VERSION 3.20)' 'project(probe CXX)' 'add_library(probe source.cpp)' > "$fixture/MFTLibNative/CMakeLists.txt"
        touch "$fixture/release-only.h"
        printf '%s\n' '#ifdef NDEBUG' '#include "../release-only.h"' '#endif' > "$fixture/MFTLibNative/source.cpp"
        if check_configured_dependencies "$fixture" "$scratch/probe" -DCMAKE_BUILD_TYPE=Release 2> "$scratch/probe-error"; then
            fail 'out-of-key Release-only header was accepted'
        fi
        grep -Fx "outside the key: $fixture/release-only.h" "$scratch/probe-error" || fail 'Release probe failed for the wrong reason'
    fi
fi
baseline=''
capture_key baseline linux-coverage toolchain 1 "$fixture"
[[ $baseline =~ ^native-linux-coverage-[0-9a-f]{32}$ ]] || fail 'real HEAD did not produce a key'
# Keep the git double out of the real Git fixtures.
(
    git() {
        [[ $# == 4 && $1 == -C && $3 == rev-parse && $4 == HEAD:* ]] || return 1
        if [[ ${4#HEAD:} == "${changed_input:-}" ]]; then printf 'changed\n'; else printf 'original\n'; fi
    }
    repeated='' comma_key='' changed='' first_key='' second_key=''
    capture_key baseline linux-coverage toolchain 1 "$fixture"
    capture_key repeated linux-coverage toolchain 1 "$fixture"
    assert_equal "$baseline" "$repeated" 'key is deterministic'
    capture_key comma_key linux-coverage toolchain review,epoch "$fixture"
    [[ $comma_key =~ ^native-linux-coverage-[0-9a-f]{32}$ ]] || fail "unsafe epoch in key: $comma_key"
    capture_key changed linux-release toolchain 1 "$fixture"
    assert_differs "$baseline" "$changed" 'flavor'
    capture_key changed linux-coverage other-toolchain 1 "$fixture"
    assert_differs "$baseline" "$changed" 'toolchain'
    capture_key changed linux-coverage toolchain 2 "$fixture"
    assert_differs "$baseline" "$changed" 'epoch'
    for path in MFTLibNative "${key_files[@]}"; do
        changed_input="$path" capture_key changed linux-coverage toolchain 1 "$fixture"
        assert_differs "$baseline" "$changed" "input $path"
    done
    capture_key first_key linux-release toolchain 1 "$scratch/elsewhere"
    capture_key second_key linux-release toolchain 1 "$scratch/other"
    assert_differs "$first_key" "$second_key" 'Linux workspace path'
    capture_key first_key windows-release toolchain 1 "$scratch/elsewhere"
    capture_key second_key windows-release toolchain 1 "$scratch/other"
    assert_equal "$first_key" "$second_key" 'Windows key ignores the workspace path'
)
# An unavailable key fails open: an empty key and exit status zero, so the workflow skips the cache and builds.
mkdir -p "$scratch/not-a-repository/scripts"
cp "$root/scripts/native-build-cache-key.sh" "$scratch/not-a-repository/scripts/"
CXX=g++ GIT_CEILING_DIRECTORIES="$scratch" GITHUB_OUTPUT="$scratch/output" bash "$scratch/not-a-repository/scripts/native-build-cache-key.sh" linux-release > /dev/null 2>&1
unavailable_key=''
read_capture unavailable_key "$scratch/output"
assert_equal 'key=' "$unavailable_key" 'unavailable key is empty'
sha256sum() { return 17; }
if native_cache_key linux-release toolchain 1 "$fixture" > /dev/null; then
    fail 'failed hash producer must not publish a cache key'
fi
unset -f sha256sum
check_linux_override() {
    local -x CXX=g++ "$1"
    local overridden_key
    capture_main_key overridden_key linux-coverage
    assert_equal 'key=' "$overridden_key" "override $1 bypasses cache"
}
for override in 'CXX=clang++' 'CXXFLAGS=-DNDEBUG' 'LDFLAGS=-s' 'CMAKE_TOOLCHAIN_FILE=custom.cmake'; do
    check_linux_override "$override"
done
(
    unset CL _CL_
    pwsh() { printf '%s\n' 'fixture toolchain'; }
    export GITHUB_ACTIONS=true GITHUB_OUTPUT=''
    windows_output='' overridden_key=''
    capture_main_key windows_output windows-release
    [[ $windows_output =~ ^key=native-windows-release-[0-9a-f]{32}$ ]] || fail 'expected a Windows key without overrides'
    CL=/Od capture_main_key overridden_key windows-release
    assert_equal 'key=' "$overridden_key" 'CL bypasses cache'
    _CL_=/Od capture_main_key overridden_key windows-release
    assert_equal 'key=' "$overridden_key" '_CL_ bypasses cache'
)
unknown_status=0
bash "$root/scripts/native-build-cache-key.sh" unknown-flavor > /dev/null 2>&1 || unknown_status=$?
assert_equal 2 "$unknown_status" 'unknown flavor is rejected'

# 5. The "native output supplied" input of the Linux scripts, against stubbed tools.
stubs="$scratch/stubs"
mkdir -p "$stubs"
for tool in cmake dotnet gcovr; do
    cat > "$stubs/$tool" << 'STUB'
#!/usr/bin/env bash
printf '%s %s\n' "$(basename "$0")" "$*" >> "$STUB_LOG"
previous=''
for argument in "$@"; do
    if [[ "$1" == test && "$previous" == --filter ]]; then printf 'test filter: %s\n' "$argument" >> "$STUB_LOG"; fi
    if [[ "$previous" == --results-directory ]]; then mkdir -p "$argument"; : > "$argument/managed.trx"; fi
    previous="$argument"
done
exit 0
STUB
    chmod +x "$stubs/$tool"
done

run_script() {
    local fixture="$1" script="$2"
    shift 2
    mkdir -p "$fixture/scripts"
    cp "$root/scripts/$script" "$root/scripts/build-linux.sh" "$fixture/scripts/"
    : > "$STUB_LOG"
    PATH="$stubs:$PATH" GCOVR="$stubs/gcovr" bash "$fixture/scripts/$script" "$@" > "$scratch/script-output" 2>&1 \
        || { cat "$scratch/script-output" >&2; fail "$script $* failed"; }
}
export STUB_LOG="$scratch/stub.log"
read_stub_log() {
    local line
    cmake_calls=0 dotnet_test_calls=0 test_filters=''
    while IFS= read -r line; do
        case "$line" in
            'cmake '*) cmake_calls=$((cmake_calls + 1)) ;;
            'dotnet test '*) dotnet_test_calls=$((dotnet_test_calls + 1)) ;;
            'test filter:'*) test_filters+="${test_filters:+$'\n'}$line" ;;
        esac
    done < "$STUB_LOG"
}

# shellcheck source=build-linux.sh
source "$root/scripts/build-linux.sh"
# shellcheck source=coverage-linux.sh
source "$root/scripts/coverage-linux.sh"

ROOT="$scratch/release"
BUILD_DIR="$ROOT/build/linux"
cmake() { calls=$((calls + 1)); }
for case_name in no-flag supplied-valid supplied-missing supplied-empty; do
    calls=0
    rm -rf "$BUILD_DIR"
    mkdir -p "$BUILD_DIR"
    case "$case_name" in
        supplied-valid) printf 'library\n' > "$BUILD_DIR/libMFTLibNative.so" ;;
        supplied-empty) : > "$BUILD_DIR/libMFTLibNative.so" ;;
    esac
    if [[ "$case_name" == no-flag ]]; then build_linux_native false; else build_linux_native true; fi
    if [[ "$case_name" == supplied-valid ]]; then
        assert_equal 0 "$calls" 'release: valid supplied output skips cmake'
    else
        assert_equal 2 "$calls" "release: $case_name configures and builds"
    fi
done
printf 'library\n' > "$BUILD_DIR/libMFTLibNative.so"
run_script "$ROOT" build-linux.sh --native-output-supplied
read_stub_log
assert_equal 2 "$cmake_calls" 'release wrapper: valid supplied output skips the native cmake, the demo still configures and builds'
assert_equal 1 "$dotnet_test_calls" 'release wrapper runs managed tests once'
assert_equal 'test filter: TestCategory=Smoke' "$test_filters" 'release wrapper selects Smoke'

ROOT="$scratch/coverage"
BUILD_DIR="$ROOT/build/linux-coverage"
ninja() { printf '%s\n' first.cpp.o second.cpp.o; }
prepare_coverage_outputs() {
    local source
    mkdir -p "$BUILD_DIR"
    printf 'library\n' > "$BUILD_DIR/libMFTLibNative.so"
    printf 'cache\n' > "$BUILD_DIR/CMakeCache.txt"
    for source in first second; do
        # An existing object is up to date even when its coverage note was lost.
        if [[ ! -f "$BUILD_DIR/$source.cpp.o" ]]; then
            touch "$BUILD_DIR/$source.cpp.o"
            printf 'notes\n' > "$BUILD_DIR/$source.cpp.gcno"
        fi
    done
}
cmake() {
    calls=$((calls + 1))
    if [[ "$1" == --build ]]; then prepare_coverage_outputs; fi
}
for case_name in no-flag failed-restore supplied-valid supplied-partial-notes supplied-no-notes supplied-no-library supplied-no-cache; do
    calls=0
    rm -rf "$BUILD_DIR"
    prepare_coverage_outputs
    touch "$BUILD_DIR/first.cpp.gcda"
    case "$case_name" in
        supplied-partial-notes) rm "$BUILD_DIR/second.cpp.gcno" ;;
        supplied-no-notes|failed-restore) rm "$BUILD_DIR"/*.gcno ;;
        supplied-no-library) rm "$BUILD_DIR/libMFTLibNative.so" ;;
        supplied-no-cache) rm "$BUILD_DIR/CMakeCache.txt" ;;
    esac
    case "$case_name" in
        no-flag)
            touch "$BUILD_DIR/local-marker"
            GITHUB_ACTIONS=false coverage_linux_native false
            [[ -e "$BUILD_DIR/local-marker" ]] || fail 'local build should be incremental' ;;
        failed-restore) GITHUB_ACTIONS=true coverage_linux_native false ;;
        *) coverage_linux_native true ;;
    esac
    if [[ "$case_name" == supplied-valid ]]; then
        assert_equal 0 "$calls" 'coverage: valid supplied build directory skips cmake'
    else
        assert_equal 2 "$calls" "coverage: $case_name configures and builds"
    fi
    [[ -s "$BUILD_DIR/first.cpp.gcno" && -s "$BUILD_DIR/second.cpp.gcno" ]] || fail "coverage: $case_name left missing notes"
    [[ ! -e "$BUILD_DIR/first.cpp.gcda" ]] || fail "coverage: $case_name clears stale gcda data"
done
ROOT="$scratch/coverage-wrapper"
BUILD_DIR="$ROOT/build/linux-coverage"
mkdir -p "$ROOT/tools"
cp "$root/tools/query_instrumentation_trx.py" "$ROOT/tools/"
prepare_coverage_outputs
printf '#!/usr/bin/env bash\nprintf "%%s\\n" first.cpp.o second.cpp.o\n' > "$stubs/ninja"
chmod +x "$stubs/ninja"
git -C "$ROOT" init -q
git -C "$ROOT" -c user.name=test -c user.email=test@example.invalid commit -q --allow-empty -m fixture
run_script "$ROOT" coverage-linux.sh --native-output-supplied
read_stub_log
assert_equal 2 "$cmake_calls" 'coverage wrapper: valid supplied build directory skips the native cmake, the demo still configures and builds'
assert_equal 1 "$dotnet_test_calls" 'coverage wrapper still runs the managed tests'
stamped_commit=''
read_capture stamped_commit "$ROOT/coverage-report/commit.txt"
assert_equal "$(git -C "$ROOT" rev-parse HEAD)" "$stamped_commit" 'coverage wrapper stamps the fixture HEAD'
status=0
PATH="$stubs:$PATH" GCOVR="$stubs/gcovr" bash "$ROOT/scripts/coverage-linux.sh" --bogus > /dev/null 2>&1 || status=$?
assert_equal 2 "$status" 'coverage rejects unknown flags'

REPORT_DIR="$ROOT/coverage-report"
MFTLibSmokeArtifactsDirectory="$scratch/private artifacts"
dotnet() {
    [[ "$1" == test ]] || return 0
    local project directory
    for project in MFTLib MFTLib.Tests; do
        directory="$scratch/private artifacts/query-tests/$project/bin/Debug/net10.0"
        mkdir -p "$directory"
        cp "$BUILD_DIR/libMFTLibNative.so" "$directory/"
    done
    printf '%s\n' '<TestRun><ResultSummary><Counters total="23" passed="23" failed="0" notExecuted="0"/></ResultSummary></TestRun>' > "$REPORT_DIR/query-instrumentation.trx"
}
coverage_linux_query_instrumentation
MFTLibSmokeArtifactsDirectory='artifacts/../../private artifacts'
coverage_linux_query_instrumentation
rm "$BUILD_DIR/libMFTLibNative.so"
if coverage_linux_query_instrumentation; then fail 'companion accepted a missing native prerequisite'; fi
[[ ! -e "$REPORT_DIR/query-instrumentation.trx" ]] || fail 'missing native prerequisite left a stale companion report'

printf 'Native build cache: all regression checks passed.\n'
