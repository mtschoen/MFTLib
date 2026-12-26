#!/usr/bin/env bash
# Runs scripts/ci-post-clean-destructive.ps1 against a throwaway repository, with a Git double that fails each status
# call in turn. Real PowerShell and real Git on purpose: the script and its Git status handling are the subject. It
# needs Windows (Git Bash) and pwsh, and fails anywhere else.
set -uo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
if [[ "$OSTYPE" != msys* && "$OSTYPE" != cygwin* ]] || ! hash pwsh 2> /dev/null; then
    printf 'The post-clean checks need Git Bash on Windows and pwsh on PATH (OSTYPE=%s).\n' "$OSTYPE" >&2
    exit 1
fi
mkdir -p "$root/artifacts" || exit 1
scratch="$(mktemp -d "$root/artifacts/ci-post-clean-tests.XXXXXXXX")" || exit 1
trap 'rm -rf -- "$scratch"' EXIT
# The ceiling keeps every Git call below from reaching this checkout's own repository.
export GIT_CEILING_DIRECTORIES="$scratch"
capture="$scratch/capture"

checks=0
failures=0
assert_equal() {
    checks=$((checks + 1))
    if [[ "$1" != "$2" ]]; then
        printf 'FAIL: expected %s, got %s\n' "$1" "$2" >&2
        failures=$((failures + 1))
    fi
}
assert_output_contains() {
    checks=$((checks + 1))
    if ! grep -qF -- "$1" "$capture"; then
        printf 'FAIL: missing %s in %s\n' "$1" "$(< "$capture")" >&2
        failures=$((failures + 1))
    fi
}

fixture="$scratch/post-clean"
git init -q "$fixture"
printf 'exit 0\n' > "$fixture/init.ps1"
printf '@exit /b 0\r\n' > "$fixture/init.bat"
git -C "$fixture" add -A
git -C "$fixture" -c user.email=ci@example.invalid -c user.name=ci commit -q -m fixture
printf 'untracked\n' > "$fixture/untracked.txt"
fixture_windows_path="$(cygpath -m "$fixture")"
run_post_clean() {
    pwsh -NoProfile -File "$root/scripts/ci-post-clean-destructive.ps1" -RepositoryRoot "$fixture_windows_path" > "$capture" 2>&1
}

run_post_clean
assert_equal 0 "$?"
fixture_untracked_exists=false
[[ -e "$fixture/untracked.txt" ]] && fixture_untracked_exists=true
assert_equal false "$fixture_untracked_exists"
printf 'exit 3\n' > "$fixture/init.ps1"
run_post_clean
assert_equal 1 "$?"
assert_output_contains 'Dirty tree after git clean -ffxd'
printf 'exit 0\n' > "$fixture/init.ps1"

fake_git="$scratch/fake-git"
mkdir -p "$fake_git"
cat > "$fake_git/git.ps1" <<'POWERSHELL'
if ($args[0] -eq "status") {
    $n = 1 + [int](Get-Content -LiteralPath "$PSScriptRoot/count" -ErrorAction SilentlyContinue)
    Set-Content -LiteralPath "$PSScriptRoot/count" -Value $n
    if ($n -eq [int]$env:FAIL_STATUS_AT) { exit 128 }
}
& $env:REAL_GIT @args
exit $LASTEXITCODE
POWERSHELL
hash git
real_git_windows_path="$(cygpath -m "${BASH_CMDS[git]}")"
for observation in 1 2 3 4 5; do
    # An empty count file reads as zero, as a missing one does.
    : > "$fake_git/count"
    REAL_GIT="$real_git_windows_path" FAIL_STATUS_AT=$observation PATH="$fake_git:$PATH" run_post_clean
    assert_equal 1 "$?"
    assert_output_contains 'git status exited with code 128'
    assert_equal "$observation" "$(tr -d '\r\n' < "$fake_git/count")"
done
git -C "$fixture" config status.showUntrackedFiles invalid
run_post_clean
assert_equal 1 "$?"
assert_output_contains 'git status exited with code'

printf 'ci-post-clean-destructive.tests.sh: %s checks, %s failures\n' "$checks" "$failures"
[[ "$failures" -eq 0 ]]
