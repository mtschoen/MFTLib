#!/usr/bin/env bash
# Offline regression checks for init.sh: a temporary copy of init.sh and build-linux.sh runs against command doubles
# that log every invocation, so the checks assert which commands init dispatches, in which order, and its exit code.
set -u
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
checks=0
failures=0

assert_true() {
    checks=$((checks + 1))
    if ! eval "$1"; then failures=$((failures + 1)); printf 'FAIL: %s\n' "$2"; fi
}

scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT

make_fixture() {
    fixture="$scratch/$1"
    mkdir -p "$fixture/repository/scripts" "$fixture/commands"
    cp "$root/init.sh" "$fixture/repository/init.sh"
    cp "$root/scripts/build-linux.sh" "$fixture/repository/scripts/build-linux.sh"
    log="$fixture/calls.log"
    : > "$log"
    for tool in "${@:2}"; do
        cat > "$fixture/commands/$tool" <<'DOUBLE'
#!/usr/bin/env bash
name="${0##*/}"
printf '%s %s\n' "$name" "$*" >> "$FIXTURE_LOG"
case "$name $*" in
    "dotnet --version") echo 10.0.100 ;;
    "g++ -dumpversion") echo 13 ;;
    "aislop --version") echo 1.0.0 ;;
esac
if [ "$name" = dotnet ] && [ "${1:-}" = restore ] && [ -n "${FIXTURE_RESTORE_FAILURE:-}" ]; then
    echo "fixture dotnet restore output"
    exit 17
fi
if [ "$name" = cmake ] && [ "${1:-}" = --build ] && [ -n "${FIXTURE_NATIVE_BUILD_FAILURE:-}" ]; then
    exit 19
fi
exit 0
DOUBLE
        chmod +x "$fixture/commands/$tool"
    done
}

run_init() {
    bash_path="$(command -v bash)"
    output="$(cd "$fixture/repository" && FIXTURE_LOG="$log" PATH="${FIXTURE_PATH:-$fixture/commands:/usr/bin:/bin}" "$bash_path" ./init.sh "$@" 2>&1)"
    status=$?
}

called() { grep -Eq "$1" "$log"; }

all_tools=(dotnet cmake ninja g++ aislop git)

# Worktree-only without a build: restore only.
make_fixture worktree-restore "${all_tools[@]}"
run_init --worktree-only
assert_true '[ "$status" -eq 0 ]' 'worktree-only restore exits 0'
assert_true 'called "^dotnet restore .*MFTLib.Tests.csproj"' 'worktree-only restores the managed projects'
assert_true '! called "^git "' 'worktree-only never calls git'
assert_true '! called "^aislop hook"' 'worktree-only installs no agent files'
assert_true '! called "^(cmake|dotnet build|dotnet test)"' 'worktree-only without --build runs no build'
assert_true '[ ! -d "$fixture/repository/.claude" ]' 'worktree-only writes no agent files'

# Worktree-only with a build: native build, then the managed Smoke tier.
make_fixture worktree-build "${all_tools[@]}"
run_init --worktree-only --build
assert_true '[ "$status" -eq 0 ]' 'worktree-only build exits 0'
assert_true 'called "^cmake --build"' 'worktree-only --build builds the native library'
assert_true 'called "^dotnet build .*MFTLib.Tests.csproj"' 'worktree-only --build builds the managed projects'
assert_true '! called "^(git|aislop hook)"' 'worktree-only --build calls neither git nor the hook installer'

# A failed restore stops before the native build.
make_fixture worktree-restore-failure "${all_tools[@]}"
FIXTURE_RESTORE_FAILURE=1 run_init --worktree-only --build
assert_true '[ "$status" -ne 0 ]' 'worktree-only restore failure is non-zero'
assert_true '! called "^cmake"' 'worktree-only restore failure stops before the native build'

# A missing dotnet SDK fails before anything runs.
make_fixture worktree-missing-dotnet cmake ninja g++
ln -s "$(command -v dirname)" "$fixture/commands/dirname"
FIXTURE_PATH="$fixture/commands" run_init --worktree-only --build
assert_true '[ "$status" -ne 0 ]' 'worktree-only fails fast without dotnet'
assert_true '[[ "$output" == *"dotnet SDK is missing"* ]]' 'worktree-only names the missing dotnet SDK'
assert_true '[ ! -s "$log" ]' 'worktree-only runs nothing after a missing prerequisite'

# Normal mode installs the agent instruction files.
make_fixture normal "${all_tools[@]}"
run_init
assert_true '[ "$status" -eq 0 ]' 'normal init exits 0'
assert_true 'called "^aislop hook install claude --project"' 'normal init installs the agent instruction files'
assert_true '! called "^cmake"' 'normal init without --build builds nothing'

make_fixture normal-restore-failure "${all_tools[@]}"
FIXTURE_RESTORE_FAILURE=1 run_init
assert_true '[ "$status" -ne 0 ]' 'a required restore failure fails init'
assert_true '! called "^aislop hook"' 'a restore failure stops before the hook install'

# A failed native build fails init and skips the managed Smoke tier.
make_fixture normal-build-failure "${all_tools[@]}"
FIXTURE_NATIVE_BUILD_FAILURE=1 run_init --build
assert_true '[ "$status" -ne 0 ]' 'a required build failure fails init'
assert_true '! called "^dotnet test"' 'the managed Smoke tier does not run after a failed native build'

# A full build selects the Release native library and runs the Smoke tier after the native build.
make_fixture normal-build "${all_tools[@]}"
run_init --build
assert_true '[ "$status" -eq 0 ]' 'normal --build exits 0'
smoke_line="$(grep -n '^dotnet test ' "$log" | head -1 | cut -d: -f1)"
native_line="$(grep -n '^cmake --build' "$log" | head -1 | cut -d: -f1)"
assert_true '[ -n "$smoke_line" ] && [ -n "$native_line" ] && [ "$native_line" -lt "$smoke_line" ]' 'the managed Smoke tier runs after the native build'
assert_true 'grep "^dotnet test " "$log" | grep -Fq -- "-p:MFTLibNativeLinuxFlavor=Release"' 'the managed Smoke tier selects the Release native library'
smoke_restore_dir="$(grep '^dotnet restore ' "$log" | grep -oE -- '-p:MFTLibSmokeArtifactsDirectory=[^ ]+' | tail -1 | cut -d= -f2-)"
smoke_test_dir="$(grep '^dotnet test ' "$log" | grep -oE -- '-p:MFTLibSmokeArtifactsDirectory=[^ ]+' | head -1 | cut -d= -f2-)"
assert_true '[ -n "$smoke_restore_dir" ] && [ "$smoke_restore_dir" = "$smoke_test_dir" ]' 'the managed Smoke tier restores and tests with the same nonempty scratch directory'
assert_true 'grep "^dotnet test " "$log" | grep -Fq -- "--no-restore"' 'the managed Smoke tier passes --no-restore'
assert_true 'grep "^dotnet test " "$log" | grep -Fq -- "--blame-hang-timeout 15m --filter TestCategory=Smoke"' 'the managed Smoke tier filters to Smoke with a hang timeout'
assert_true 'grep "^dotnet build " "$log" | tail -1 | grep -Fq -- "-p:MFTLibNativeLinuxFlavor=Release"' 'the final managed build selects the Release native library'

if [ "$failures" -ne 0 ]; then
    printf 'init.sh regression checks failed: %d of %d\n' "$failures" "$checks" >&2
    exit 1
fi
printf 'init.sh regression checks passed: %d checks.\n' "$checks"
