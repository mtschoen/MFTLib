#!/usr/bin/env bash
# shellcheck disable=SC1091,SC2034,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Structural workflow checks and the destructive post-clean fixture.
# Sourced by scripts/ci-preflight.tests.sh.

# Parse the workflow and assert its job conditions, commands, dependencies and step guards structurally.
workflow_python=''
for interpreter in python3 python; do
    if "$interpreter" -c 'import yaml' > /dev/null 2>&1; then
        workflow_python="$interpreter"
        break
    fi
done
[[ -n "$workflow_python" ]] || { printf 'Python with PyYAML is required for workflow checks.\n' >&2; exit 1; }
"$workflow_python" -B "$root/tools/test_check_workflow.py" > "$capture" 2>&1
assert_equal 0 "$?"
"$workflow_python" -B "$root/tools/check_workflow.py" "$root" > "$capture" 2>&1
assert_equal 0 "$?"
read_capture output "$capture"
assert_contains "$output" 'check_workflow.py: 0 failures'
read_capture file_text "$root/.gitea/workflows/aislop.yml"
count_lines_containing "$file_text" 'skip_build'
assert_equal 1 "$line_count"

# The Actions runner exports RUNNER_OS=windows (any casing) only in the Windows job; the post-clean fixture is required there.
# Sets fixture_gap_text to what is missing when that job cannot run the fixture, or to nothing otherwise.
post_clean_fixture_gap() {
    local runner_os="$1" shell_type="$2" pwsh_path="$3"
    fixture_gap_text=''
    [[ "${runner_os,,}" == windows ]] || return 0
    [[ ( "$shell_type" == msys* || "$shell_type" == cygwin* ) && -n "$pwsh_path" ]] && return 0
    printf -v fixture_gap_text 'Windows post-clean fixture cannot run: OSTYPE=%s (needs msys* or cygwin*), pwsh=%s' "$shell_type" "${pwsh_path:-not found on PATH}"
}
post_clean_fixture_gap Linux linux-gnu ''
assert_equal '' "$fixture_gap_text"
post_clean_fixture_gap '' linux-gnu ''
assert_equal '' "$fixture_gap_text"
post_clean_fixture_gap Windows msys /c/pwsh.exe
assert_equal '' "$fixture_gap_text"
post_clean_fixture_gap windows msys /c/pwsh.exe
assert_equal '' "$fixture_gap_text"
post_clean_fixture_gap Windows cygwin /c/pwsh.exe
assert_equal '' "$fixture_gap_text"
post_clean_fixture_gap windows msys ''
assert_equal 'Windows post-clean fixture cannot run: OSTYPE=msys (needs msys* or cygwin*), pwsh=not found on PATH' "$fixture_gap_text"
post_clean_fixture_gap Windows msys ''
assert_equal 'Windows post-clean fixture cannot run: OSTYPE=msys (needs msys* or cygwin*), pwsh=not found on PATH' "$fixture_gap_text"
post_clean_fixture_gap Windows linux-gnu /usr/bin/pwsh
assert_equal 'Windows post-clean fixture cannot run: OSTYPE=linux-gnu (needs msys* or cygwin*), pwsh=/usr/bin/pwsh' "$fixture_gap_text"
# hash records the command's path in BASH_CMDS without a command substitution.
pwsh_path=''
if hash pwsh 2> /dev/null; then pwsh_path="${BASH_CMDS[pwsh]}"; fi
post_clean_fixture_gap "${RUNNER_OS:-}" "$OSTYPE" "$pwsh_path"
if [[ -n "$fixture_gap_text" ]]; then
    checks=$((checks + 1))
    failures=$((failures + 1))
    printf 'FAIL: %s\n' "$fixture_gap_text" >&2
fi

# Real PowerShell and real Git on purpose: the destructive post-clean script and its Git status handling are the
# subject. The fixture lives in the scratch directory, which the exit trap deletes.
if [[ ( "$OSTYPE" == msys* || "$OSTYPE" == cygwin* ) && -n "$pwsh_path" ]]; then
    fixture_failures="$failures"
    fixture="$scratch/post-clean"
    git init -q "$fixture"
    printf 'exit 0\n' > "$fixture/init.ps1"
    printf '@exit /b 0\r\n' > "$fixture/init.bat"
    git -C "$fixture" add -A
    git -C "$fixture" -c user.email=ci@example.invalid -c user.name=ci commit -q -m fixture
    printf 'untracked\n' > "$fixture/untracked.txt"
    fixture_windows_path="$(cygpath -m "$fixture")"
    pwsh -NoProfile -File "$root/scripts/ci-post-clean-destructive.ps1" -RepositoryRoot "$fixture_windows_path" > /dev/null
    assert_equal 0 "$?"
    fixture_untracked_exists=false
    [[ -e "$fixture/untracked.txt" ]] && fixture_untracked_exists=true
    assert_equal false "$fixture_untracked_exists"
    printf 'exit 3\n' > "$fixture/init.ps1"
    pwsh -NoProfile -File "$root/scripts/ci-post-clean-destructive.ps1" -RepositoryRoot "$fixture_windows_path" > "$capture"
    assert_equal 1 "$?"
    read_capture output "$capture"
    assert_contains "$output" 'Dirty tree after git clean -ffxd'
    printf 'exit 0\n' > "$fixture/init.ps1"
    fake_git="$scratch/fake-git"
    mkdir -p "$fake_git"
    IFS= read -r -d '' fake_git_script <<'POWERSHELL' || true
if ($args[0] -eq "status") {
    $n = 1 + [int](Get-Content -LiteralPath "$PSScriptRoot/count" -ErrorAction SilentlyContinue)
    Set-Content -LiteralPath "$PSScriptRoot/count" -Value $n
    if ($n -eq [int]$env:FAIL_STATUS_AT) { exit 128 }
}
& $env:REAL_GIT @args
exit $LASTEXITCODE
POWERSHELL
    printf '%s' "$fake_git_script" > "$fake_git/git.ps1"
    hash git
    real_git_windows_path="$(cygpath -m "${BASH_CMDS[git]}")"
    for observation in 1 2 3 4 5; do
        # An empty count file reads as zero, as a missing one does.
        : > "$fake_git/count"
        REAL_GIT="$real_git_windows_path" FAIL_STATUS_AT=$observation PATH="$fake_git:$PATH" \
            pwsh -NoProfile -File "$root/scripts/ci-post-clean-destructive.ps1" -RepositoryRoot "$fixture_windows_path" > "$capture" 2>&1
        assert_equal 1 "$?"
        read_capture output "$capture"
        assert_contains "$output" 'git status exited with code 128'
        read_capture status_count "$fake_git/count"
        assert_equal "$observation" "${status_count//[$'\r\n']/}"
    done
    printf 'exit 0
' > "$fixture/init.ps1"
    git -C "$fixture" config status.showUntrackedFiles invalid
    pwsh -NoProfile -File "$root/scripts/ci-post-clean-destructive.ps1" -RepositoryRoot "$fixture_windows_path" > "$capture" 2>&1
    assert_equal 1 "$?"
    read_capture output "$capture"
    assert_contains "$output" 'git status exited with code'
    if [[ "$failures" -eq "$fixture_failures" ]]; then
        printf 'PASS: post-clean fixture\n'
    fi
fi
