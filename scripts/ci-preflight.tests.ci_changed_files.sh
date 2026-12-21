#!/usr/bin/env bash
# shellcheck disable=SC1091,SC2034,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Classifier failure containment and the CI changed-files detector.
# Sourced by scripts/ci-preflight.tests.sh.

git_log="$scratch/git calls.txt"
export GITHUB_OUTPUT="$scratch/actions output.txt"

mkdir -p "$scratch/tools" "$scratch/scripts"
cp "$root/tools/ci-preflight.sh" "$scratch/tools/"
# These cases source a copy of the dispatcher whose root is the scratch directory, so each keeps a subshell: the
# copy redefines the dispatcher's root and functions, which must not leak into this shell.
output="$(
    exec 2>&1
    source "$scratch/tools/ci-preflight.sh" || exit 2
    preflight_platform() { printf 'windows'; }
    preflight_execute() { :; }
    preflight_changed_paths() { printf 'docs/page.md\n'; }
    preflight_main --changed-from main && preflight_main --all && preflight_main --only docs
)"
assert_equal 0 "$?"
assert_contains "$output" 'changed-file classification failed; running all gates'
count_exact_lines "$output" 'PASS windows'
assert_equal 2 "$line_count"
count_exact_lines "$output" 'PASS build-script'
assert_equal 2 "$line_count"
count_exact_lines "$output" 'PASS docs'
assert_equal 3 "$line_count"

# A classifier that exits, even successfully, cannot end preflight or select fewer gates.
for early_exit in 'exit 9' 'exit 0' 'changed_files_skip_build() { printf "true\n"; return 9; }' 'changed_files_path_scopes() { printf "release-offline\n"; return 9; }'; do
    printf 'source "%s/scripts/changed-files.sh"\n' "$root" > "$scratch/scripts/changed-files.sh"
    printf '%s\n' "$early_exit" >> "$scratch/scripts/changed-files.sh"
    [[ "$early_exit" == exit* ]] && printf '%s\n' "$early_exit" > "$scratch/scripts/changed-files.sh"
    output="$(
        exec 2>&1
        source "$scratch/tools/ci-preflight.sh" || exit 2
        preflight_platform() { printf 'windows'; }
        preflight_execute() { printf 'EXECUTED %s\n' "$1"; }
        preflight_changed_paths() { printf 'docs/page.md\n'; }
        preflight_main --changed-from main
    )"
    assert_equal 0 "$?"
    assert_contains "$output" 'changed-file classification failed; running all gates'
    assert_contains "$output" 'EXECUTED windows'
    assert_contains "$output" 'PASS build-script'
    assert_contains "$output" 'PREFLIGHT PASS'
done

# Sets expected_outputs to the GITHUB_OUTPUT text the detector should leave.
expected_ci_outputs() {
    local skip="$1" selected="$2" pin_only="${3:-false}" scope value
    [[ "$selected" == all ]] && selected="$all_path_scopes"
    printf -v expected_outputs 'existing=value\nverified_run=\nskip_build=%s\npin_only=%s' "$skip" "$pin_only"
    for scope in $all_path_scopes; do
        value=false
        if [[ " $selected " == *" $scope "* ]]; then value=true; fi
        printf -v expected_outputs '%s\nrun_%s=%s' "$expected_outputs" "${scope//-/_}" "$value"
    done
}
# The detector runs in this shell. Its Git boundary is the git double below, defined until the CLI section replaces
# it; a failing classifier is redefined for one case and restored by sourcing the classifier again.
git() {
    [[ "$1" == rev-parse ]] || printf '%s\n' "$*" >> "$git_log"
    case "$1" in
        rev-parse)
            printf '%s\n' "$shallow_state" ;;
        fetch)
            printf '%s\n' 'docs/fetch-diagnostic.md'
            return "$fetch_status" ;;
        diff)
            printf '%s' "$diff_paths"
            return "$diff_status" ;;
        *) printf 'Unexpected git command: %s\n' "$*" >&2; return 97 ;;
    esac
}
run_ci_case() {
    local expected="$1" requested_scopes="${2:-all}" expected_pin_only="${3:-false}" actual_outputs
    : > "$git_log"
    printf 'existing=value\n' > "$GITHUB_OUTPUT"
    case "${failing_classifier:-}" in
        skip-build) changed_files_skip_build() { printf 'true\n'; return 9; } ;;
        path-scopes) changed_files_path_scopes() { return 9; } ;;
        pin-only) changed_files_pin_only() { printf 'true\n'; return 9; } ;;
    esac
    ci_changed_files_main > "$capture"
    status=$?
    if [[ -n "${failing_classifier:-}" ]]; then source "$root/scripts/changed-files.sh"; fi
    assert_equal 0 "$status"
    expected_ci_outputs "$expected" "$requested_scopes" "$expected_pin_only"
    read_capture actual_outputs "$GITHUB_OUTPUT"
    assert_equal "$expected_outputs" "$actual_outputs"
}

export GITHUB_EVENT_NAME=pull_request GITHUB_BASE_REF=main
shallow_state=true
fetch_status=0 diff_status=0 diff_paths=$'docs/page.md\nREADME.md\n'
run_ci_case true linux-package-build
read_capture git_calls "$git_log"
assert_equal $'fetch --no-tags --unshallow origin main\ndiff --no-renames --name-only FETCH_HEAD...HEAD --' "$git_calls"

shallow_state=false
run_ci_case true linux-package-build
read_capture git_calls "$git_log"
assert_equal $'fetch --no-tags origin main\ndiff --no-renames --name-only FETCH_HEAD...HEAD --' "$git_calls"
shallow_state=true
for diff_paths in '' $'docs/page.md\nnew.cs' 'Docs/page.md' '.gitea/workflows/test.yml' 'scripts/changed-files.sh'; do
    run_ci_case false
done
diff_paths=$'MFTLib/Code.cs\ndocs/page.md\n'
run_ci_case false linux-package-build
diff_paths=$'README.md\ntools/coverage_decrease.py\n'
run_ci_case false 'generate-test-report linux-package-build'
diff_paths='scripts/build-windows.tests.ps1'
run_ci_case false 'build-script coverage-child'
diff_paths=$'scripts/init.tests.sh\nMFTLib/Code.cs'
run_ci_case false 'coverage-child init linux-package-build'
diff_paths='CHANGELOG.md'
run_ci_case true release-offline
diff_paths='docs/Example.csproj'
run_ci_case true 'build-script linux-package-build'
diff_paths='.aislop/fork-commit'
run_ci_case true none true
diff_paths=$'.aislop/fork-commit\nREADME.md'
run_ci_case false all
diff_paths=$'MFTLib/Code.cs\n.aislop/fork-commit'
run_ci_case false all
diff_paths=$'.aislop/fork-commit\nscripts/changed-files.sh'
run_ci_case false
diff_paths='docs/page.md'
diff_status=23
run_ci_case false
read_capture git_calls "$git_log"
assert_contains "$git_calls" 'diff --no-renames --name-only'
diff_status=0
fetch_status=24
run_ci_case false
read_capture git_calls "$git_log"
assert_equal 'fetch --no-tags --unshallow origin main' "$git_calls"
fetch_status=0

# A failing classifier runs everything, whatever it printed.
for diff_paths in 'MFTLib/Code.cs' 'docs/page.md' '.aislop/fork-commit'; do
    for failing_classifier in skip-build path-scopes pin-only; do
        run_ci_case false
    done
done
failing_classifier=''

# Even a docs-only push with valid endpoints gets the full run without inspecting Git.
export EVENT_BEFORE=1111111111111111111111111111111111111111 EVENT_AFTER=2222222222222222222222222222222222222222
for GITHUB_EVENT_NAME in '' workflow_dispatch unknown push schedule; do
    run_ci_case false
    read_capture git_calls "$git_log"
    assert_equal '' "$git_calls"
done
# A push to main reuses a merge-train run only when the lookup names one: every gate step is then skipped by the
# existing guards (skip_build and every run_<scope> false) and verified_run carries the run id. Any other answer, or any
# other ref or event, leaves the full run and an empty verified_run.
real_ci_verified_tree_run="$(declare -f ci_verified_tree_run)"
GITHUB_EVENT_NAME=push
for answer in 4242 '' 'not-a-number' $'12\n34'; do
    ci_verified_tree_run() { printf '%s' "$answer"; }
    : > "$git_log"
    printf 'existing=value\n' > "$GITHUB_OUTPUT"
    GITHUB_REF=refs/heads/main ci_changed_files_main > "$capture"
    assert_equal 0 "$?"
    if [[ "$answer" == 4242 ]]; then
        expected_ci_outputs true none
        expected_outputs="${expected_outputs/verified_run=/verified_run=4242}"
    else
        expected_ci_outputs false all
    fi
    read_capture actual_outputs "$GITHUB_OUTPUT"
    assert_equal "$expected_outputs" "$actual_outputs"
    read_capture git_calls "$git_log"
    assert_equal '' "$git_calls"
done
eval "$real_ci_verified_tree_run"
# The real lookup never starts Python off main: a stub interpreter on PATH would record any launch.
stub_directory="$scratch/python-stub"
mkdir -p "$stub_directory"
printf '#!/usr/bin/env bash\nprintf launched >> "%s/launched"\nprintf "4242\\n"\n' "$stub_directory" > "$stub_directory/python3"
chmod +x "$stub_directory/python3"
unset TIMING_REPORT_SHA
for ref in refs/heads/feature refs/heads/pr-crew/merge-train/batch refs/tags/main ''; do
    GITHUB_REF="$ref" PATH="$stub_directory:$PATH" ci_verified_tree_run > "$capture"
    read_capture cli_output "$capture"
    assert_equal '' "$cli_output"
done
GITHUB_EVENT_NAME=pull_request GITHUB_REF=refs/heads/main PATH="$stub_directory:$PATH" ci_verified_tree_run > "$capture"
launch_observed=false
if [[ -e "$stub_directory/launched" ]]; then launch_observed=true; fi
assert_equal false "$launch_observed"
GITHUB_EVENT_NAME=push
GITHUB_REF=refs/heads/main PATH="$stub_directory:$PATH" ci_verified_tree_run > "$capture"
launch_observed=false
if [[ -e "$stub_directory/launched" ]]; then launch_observed=true; fi
assert_equal true "$launch_observed"
# A configured Linux timing reporter needs a fresh main-push test run even if lookup would find a match.
printf 'existing=value\n' > "$GITHUB_OUTPUT"
GITHUB_REF=refs/heads/main TIMING_REPORT_SHA="$EVENT_AFTER" PATH="$stub_directory:$PATH" ci_changed_files_main > "$capture"
expected_ci_outputs false all
read_capture actual_outputs "$GITHUB_OUTPUT"
assert_equal "$expected_outputs" "$actual_outputs"
unset GITHUB_REF
GITHUB_EVENT_NAME=pull_request
GITHUB_BASE_REF=''
run_ci_case false
read_capture git_calls "$git_log"
assert_equal '' "$git_calls"
GITHUB_BASE_REF=missing-reference
fetch_status=1
run_ci_case false
read_capture git_calls "$git_log"
assert_equal 'fetch --no-tags --unshallow origin missing-reference' "$git_calls"
fetch_status=0
GITHUB_BASE_REF=main

# Direct CLI proves execution guard, env inputs, append semantics, and spaced path.
# Unknown event cannot legitimately invoke Git.
git() {
    printf 'Unexpected CLI git command: %s\n' "$*" >> "$git_log"
    return 97
}
export -f git
export git_log
GITHUB_EVENT_NAME=unknown
: > "$git_log"
printf 'existing=value\n' > "$GITHUB_OUTPUT"
# Real launches of the detector script on purpose: its direct-execution guard is the subject.
bash "$root/scripts/ci-changed-files.sh" > "$capture"
assert_equal 0 "$?"
expected_ci_outputs false all
read_capture emitted_outputs "$GITHUB_OUTPUT"
assert_equal "$expected_outputs" "$emitted_outputs"
read_capture git_calls "$git_log"
assert_equal '' "$git_calls"
GITHUB_OUTPUT="$scratch/missing/output" bash "$root/scripts/ci-changed-files.sh" > "$capture" 2>&1
status=$?
assert_equal 1 "$status"
GITHUB_OUTPUT='' bash "$root/scripts/ci-changed-files.sh" > "$capture" 2>&1
status=$?
assert_equal 1 "$status"
read_capture git_calls "$git_log"
assert_equal '' "$git_calls"
unset -f git
