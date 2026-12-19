#!/usr/bin/env bash
# Offline dispatcher contracts with gate and executable boundary doubles.
# shellcheck disable=SC1091 # the sources are resolved from $root at run time, so no static path names them
# shellcheck disable=SC2329 # the stub functions below are called indirectly by the sourced code under test
set -uo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$root/tools/ci-preflight.sh" || exit 1
source "$root/scripts/changed-files.sh" || exit 1
source "$root/scripts/ci-changed-files.sh" || exit 1
# The cases run in this one shell wherever they can: on Windows every fork (a command substitution, a pipeline, a
# subshell or an external tool) costs tens of milliseconds, so output is captured through a file and parsed with
# builtins. A case keeps a subshell only where it changes shell state the dispatcher would otherwise leak, and says so.
# The dispatcher's own subshells (each gate, the classifier) are part of the contract under test and stay.
real_functions="$(declare -f preflight_execute preflight_changed_paths)"
real_functions="${real_functions/preflight_execute ()/real_preflight_execute ()}"
eval "${real_functions/preflight_changed_paths ()/real_preflight_changed_paths ()}"
mkdir -p "$root/artifacts" || exit 1
scratch="$(mktemp -d "$root/artifacts/ci-preflight-tests.XXXXXXXX")" || exit 1
trap 'rm -rf -- "$scratch"' EXIT
# The scratch directory sits inside this checkout; the ceiling keeps every real Git call below it from ever
# reaching the checkout's own repository, even if a fixture repository failed to initialize.
export GIT_CEILING_DIRECTORIES="$scratch"
capture="$scratch/capture"

# Reads a captured file into the named variable, dropping trailing newlines as a command substitution does.
read_capture() {
    local -n read_target="$1"
    IFS= read -r -d '' read_target < "$2" || true
    read_target="${read_target%"${read_target##*[!$'\n']}"}"
}
# Variables that only read_capture assigns, through its name reference.
cli_output='' git_calls='' emitted_outputs='' file_text='' status_count=''

# Sets line_count to the number of lines of $1 equal to $2 (grep -cx).
count_exact_lines() {
    local line
    line_count=0
    while IFS= read -r line; do
        [[ "$line" == "$2" ]] && line_count=$((line_count + 1))
    done <<< "$1"
}

# Sets line_count to the number of lines of $1 that contain $2 (grep -c with a fixed string).
count_lines_containing() {
    local line
    line_count=0
    while IFS= read -r line; do
        [[ "$line" == *"$2"* ]] && line_count=$((line_count + 1))
    done <<< "$1"
}

failures=0
checks=0
assert_contains() {
    checks=$((checks + 1))
    if [[ "$1" != *"$2"* ]]; then
        printf 'FAIL: missing %s in %s\n' "$2" "$1" >&2
        failures=$((failures + 1))
    fi
}
assert_equal() {
    checks=$((checks + 1))
    if [[ "$1" != "$2" ]]; then
        printf 'FAIL: expected %s, got %s\n' "$1" "$2" >&2
        failures=$((failures + 1))
    fi
}
preflight_platform() { printf 'windows'; }
preflight_execute() {
    printf 'EXECUTED %s\n' "$1"
    [[ "$1" != "${failing_gate:-}" ]]
}
preflight_changed_paths() { printf '%s\n' "$changed_paths"; return "$inspection_status"; }
run_case() {
    preflight_main "$@" > "$capture" 2>&1
    status=$?
    read_capture output "$capture"
}

for arguments in '' '--unknown' '--only' '--changed-from' '--only missing' '--all --only docs' '--all --all'; do
    # Intentional splitting models these literal CLI argument vectors.
    read -r -a vector <<< "$arguments"
    run_case "${vector[@]}"
    assert_equal 2 "$status"
done

run_case --only scripts
assert_equal 0 "$status"
assert_contains "$output" 'PASS script-syntax'
assert_contains "$output" 'PASS script-syntax-tests'
failing_gate='script-syntax'
run_case --only scripts
assert_equal 1 "$status"
assert_contains "$output" 'FAIL script-syntax'
assert_contains "$output" 'PASS script-syntax-tests'
failing_gate=''

run_case --only generate-test-report
assert_equal 0 "$status"
assert_contains "$output" 'PASS generate-test-report'

failing_gate=build-script
run_case --all
assert_equal 1 "$status"
assert_contains "$output" 'FAIL build-script'
assert_contains "$output" 'PASS coverage-child'
assert_contains "$output" 'PASS windows'
assert_contains "$output" 'PASS windows-package-smoke'
assert_contains "$output" 'PASS aislop'
assert_contains "$output" 'SKIP linux: requires linux (host windows)'
assert_contains "$output" 'SKIP sync-publication: workflow runs hourly on main and on dispatch, writes consumer repositories (all hosts)'
assert_contains "$output" 'PREFLIGHT FAIL'
failing_gate=''

failing_gate=coverage-child
run_case --only build-script
assert_equal 1 "$status"
assert_contains "$output" 'FAIL coverage-child'
failing_gate=''

run_case --only windows
assert_equal 0 "$status"
assert_contains "$output" 'PASS windows'
assert_contains "$output" 'PASS windows-package-smoke'
assert_contains "$output" 'PASS init-pester'
run_case --only init
assert_equal 0 "$status"
assert_contains "$output" 'PASS init-pester'
assert_contains "$output" 'SKIP init-linux: requires linux (host windows)'
failing_gate=init-pester
run_case --only windows
assert_equal 1 "$status"
assert_contains "$output" 'FAIL init-pester'
assert_contains "$output" 'PASS windows-package-smoke'
failing_gate=''

run_case --only docs --only coverage-status
assert_equal 0 "$status"
assert_contains "$output" 'Preflight; host windows; selection only'
assert_contains "$output" 'PASS docs'
assert_contains "$output" 'PASS coverage-status'
assert_contains "$output" 'PREFLIGHT PASS (selected host gates only)'
if [[ "$output" == *'EXECUTED windows'* ]]; then failures=$((failures + 1)); fi

check_path_case() {
    local expected="$1" paths="$2" decision decision_status
    changed_files_skip_build <<< "$paths" > "$capture"
    decision_status=$?
    read_capture decision "$capture"
    assert_equal 0 "$decision_status"
    assert_equal "$expected" "$decision"
    changed_paths="$paths"
    inspection_status=0
    run_case --changed-from main
    assert_equal 0 "$status"
    if [[ "$expected" == true ]]; then
        assert_contains "$output" 'SKIP windows: workflow docs-only/pin-only filter'
        assert_contains "$output" 'SKIP init-pester: changed paths exercise none of its inputs'
        assert_contains "$output" 'SKIP generate-test-report: changed paths exercise none of its inputs'
    else
        assert_contains "$output" 'PASS windows'
    fi
    assert_contains "$output" 'PASS docs'
    assert_contains "$output" 'PASS script-syntax'
    assert_contains "$output" 'PASS script-syntax-tests'
    assert_contains "$output" 'PASS aislop'
}

# The pin-only verdict is true only when every changed path is exactly the aislop pin file.
check_pin_only_case() {
    local expected="$1" paths="$2" decision
    changed_files_pin_only <<< "$paths" > "$capture"
    assert_equal 0 "$?"
    read_capture decision "$capture"
    assert_equal "$expected" "$decision"
}
for paths in '.aislop/fork-commit' $'.aislop/fork-commit\r\n' $'\n.aislop/fork-commit\n'; do
    check_pin_only_case true "$paths"
done
for paths in \
    '' $'\n\r\n' $'.aislop/fork-commit\nREADME.md' $'.aislop/fork-commit\ndocs/page.md' \
    $'.aislop/fork-commit\n.aislop/config.yml' $'.aislop/fork-commit\nMFTLib/Code.cs' 'docs/page.md' \
    '.AISLOP/fork-commit' '.aislop/FORK-COMMIT' '.aislop/fork-commit-extra' ' .aislop/fork-commit' \
    './.aislop/fork-commit' '.aislop//fork-commit' '.aislop/fork-commit/' '.aislop\\fork-commit'; do
    check_pin_only_case false "$paths"
done
# Real launches of the executable on purpose: the CLI entry point and its option parsing are the subject.
bash "$root/scripts/changed-files.sh" --pin-only <<< '.aislop/fork-commit' > "$capture"
read_capture cli_output "$capture"
assert_equal true "$cli_output"
bash "$root/scripts/changed-files.sh" --pin-only <<< $'.aislop/fork-commit\nREADME.md' > "$capture"
read_capture cli_output "$capture"
assert_equal false "$cli_output"
bash -O nocasematch "$root/scripts/changed-files.sh" --pin-only <<< '.AISLOP/fork-commit' > "$capture"
read_capture cli_output "$capture"
assert_equal false "$cli_output"

for paths in \
    'docs/quality-gates.md' '.aislop/fork-commit' 'AGENTS.md' \
    $'docs/page.md\nREADME.md' 'Release Notes.md' ' README.md' \
    'docs/design notes.txt' 'docs/nested/UPPER.MD' \
    $'docs/page.md\r\nREADME.md\r\n' $'\ndocs/page.md\n'; do
    check_path_case true "$paths"
done
for paths in \
    '' $'\n\r\n' '   ' $'\t\r\n' $'docs/page.md\n   \n' \
    '.md' 'nested/README.md' 'MFTLib/Code.cs' $'docs/page.md\nnew.cs' \
    'Docs/page.md' 'DOCS/page.md' 'README.MD' '.AISLOP/fork-commit' \
    '.aislop/FORK-COMMIT' '.aislop/fork-commit-extra' $'.aislop/fork-commit\nREADME.md' \
    ' docs/page.md' 'README.md ' 'docs\page.md' 'nested\README.md' \
    './README.md' '/README.md' 'docs/../Code.cs' 'docs/./page.md' \
    'docs//page.md' 'docs/' $'docs/tab\tname.md' '"docs/quoted\\nname.md"'; do
    check_path_case false "$paths"
done

# Path scopes: each tooling self-test is selected by its own inputs; unknown, unsafe or empty input selects all.
all_path_scopes='preflight-tests build-script aislop-tests coverage-child coverage-status generate-test-report release-offline init sync linux-package-tests init-pester benchmark-report native-build-cache nightly-alert added-lines verified-tree linux-package-build'
check_scope_case() {
    local expected="$1" paths="$2" selection
    changed_files_path_scopes <<< "$paths" > "$capture"
    assert_equal 0 "$?"
    read_capture selection "$capture"
    selection="${selection//$'\n'/ }"
    selection="${selection% }"
    if [[ "$expected" != "$selection" ]]; then
        printf 'FAIL: path scopes for [%s]\n' "$paths" >&2
    fi
    assert_equal "$expected" "$selection"
}
while IFS='|' read -r expected paths; do
    [[ "$expected" == all ]] && expected="$all_path_scopes"
    printf -v expanded_paths '%b' "$paths"
    check_scope_case "$expected" "$expanded_paths"
done <<'CASES'
linux-package-build|MFTLib/Index/FileIndex.cs
linux-package-build|MFTLib/Index/FileIndex.cs\ndocs/page.md\nREADME.md
linux-package-build|MFTLib.Tests/Index/FileIndexTests.cs\nMFTLibTestExtensions/JournalIsolation.cs
native-build-cache linux-package-build|MFTLibNative/src/parse.cpp\nMFTLibNative/CMakeLists.txt
linux-package-build|SampleProgram.Direct/Program.cs\nSampleProgram.Shared/Host.cs\nSampleProgram.Watch/Program.cs
linux-package-build|Benchmark/baselines/report.json\nExternalAnnotations/MFTLib.xml
linux-package-build|LICENSE.txt
|.plan\n.maintenance.json\nMFTLib.sln.DotSettings\nTEST-REPORT.md
linux-package-build|scripts/package-smoke/Program.cs\nscripts/package-smoke/Directory.Build.props\nscripts/package-smoke/packages.lock.json
build-script native-build-cache linux-package-build|MFTLibNative/MFTLibNative.vcxproj
build-script linux-package-build|MFTLib/MFTLib.csproj
build-script linux-package-build|scripts/package-smoke/PackageSmoke.csproj
build-script native-build-cache linux-package-build|Directory.Build.props\nDirectory.Build.targets\nMFTLib.sln\nMFTLibNative.Linux.props\nnative-coverage.runsettings
build-script coverage-status linux-package-build|MFTLib.Tests/MFTLib.Tests.csproj
preflight-tests coverage-child|scripts/ci-post-clean-destructive.ps1
build-script coverage-child|scripts/build-windows.tests.ps1
build-script coverage-child|scripts/build-windows.companion.tests.ps1
build-script coverage-child|scripts/test-query-instrumentation.ps1
build-script coverage-child|scripts/coverage-log.ps1
build-script coverage-child init native-build-cache|scripts/build-windows.ps1
build-script coverage-child release-offline init init-pester native-build-cache|scripts/windows-tools.ps1
aislop-tests coverage-child|scripts/ci-aislop.ps1
aislop-tests|.gitignore
coverage-child|scripts/native-coverage-elevated.ps1
coverage-child|scripts/smoke-package-windows.ps1
coverage-child coverage-status|scripts/coverage-status.ps1
build-script coverage-child coverage-status|scripts/run-coverage.ps1
build-script coverage-child|scripts/run-tests.ps1
coverage-child|scripts/run-tests-linux.sh
coverage-child added-lines|scripts/added-lines-report.sh
coverage-child added-lines|scripts/added-lines-report.tests.sh
coverage-child coverage-status native-build-cache|scripts/coverage-linux.sh
generate-test-report|tools/generate_test_report.py
generate-test-report|tools/test_generate_test_report.py
generate-test-report|tools/coverage_decrease.py
generate-test-report|tools/test_coverage_decrease.py
generate-test-report|tools/coverage_floor.py
generate-test-report|tools/test_coverage_floor.py
generate-test-report|tools/combine_coverage.py
generate-test-report|tools/test_combine_coverage.py
generate-test-report|tools/nightly-coverage-floors.json
nightly-alert|tools/nightly_alert_issue.py
nightly-alert|tools/test_nightly_alert_issue.py
coverage-child release-offline|scripts/test-release-notes.ps1
coverage-child release-offline|scripts/test-release-package-validation.ps1
release-offline linux-package-build|scripts/QueryInstrumentationMetadata.cs
build-script coverage-child release-offline|scripts/release.ps1
release-offline|CHANGELOG.md
coverage-child init|scripts/init.tests.sh
init init-pester|init.bat
build-script init|init.sh
build-script init init-pester|init.ps1
coverage-child init native-build-cache linux-package-build|scripts/build-linux.sh
coverage-child init-pester|scripts/init.tests.ps1
coverage-child init-pester|scripts/test-init-pester.ps1
coverage-child benchmark-report|scripts/benchmark-report.tests.ps1
coverage-child benchmark-report|scripts/benchmark-report-workflow.tests.sh
coverage-child benchmark-report|scripts/publish-test-report-summary.sh
coverage-child benchmark-report|scripts/benchmark-quiet-gate.ps1
coverage-child benchmark-report|scripts/benchmark-report-refresh.ps1
coverage-child native-build-cache|scripts/native-build-cache.tests.sh
coverage-child native-build-cache linux-package-build|scripts/native-build-cache-key.sh
coverage-child sync|scripts/sync_consumers.sh
coverage-child sync|scripts/consumer_inputs.sh
sync|scripts/consumer_inputs.txt
sync|scripts/expected_consumers.txt
coverage-child sync|scripts/expected_consumers.sh
coverage-child linux-package-tests|scripts/check-linux-native.tests.sh
coverage-child linux-package-tests linux-package-build|scripts/check-linux-native.sh
coverage-child linux-package-build|scripts/smoke-package-linux.sh
verified-tree|tools/verified_tree.py
verified-tree|tools/test_verified_tree.py
build-script coverage-child coverage-status linux-package-build|scripts/test-coverage-status.ps1\nMFTLib/Code.cs\nMFTLib/MFTLib.csproj
all|
all|\n
all|
all|.gitea/workflows/test.yml
all|.gitea/workflows/aislop.yml
all|scripts/changed-files.sh
all|scripts/ci-changed-files.sh
all|tools/ci-preflight.sh
all|scripts/ci-preflight.tests.sh
all|newdir/file.txt
all|scripts/new-tool.py
coverage-child|scripts/package-smoke/Fixture.PS1
coverage-child|scripts/Tool.SH\nscripts/nested/Tool.Cmd
all|scripts/package-smoke/Notes.txt
all|.editorconfig
all|MFTLib/Code.cs\nunknown.txt
all|mftlib/Code.cs
all|Scripts/build-windows.ps1
all|MFTLib\\Code.cs
all|/MFTLib/Code.cs
all|MFTLib/../scripts/x.ps1
all|MFTLib//Code.cs
all|MFTLib/
CASES
bash "$root/scripts/changed-files.sh" --unknown-option <<< 'MFTLib/Code.cs' > "$capture" 2> /dev/null
assert_equal 2 "$?"
read_capture selection "$capture"
assert_equal '' "$selection"
# The documented no-argument CLI and the --path-scopes CLI each get one real launch of the executable.
bash "$root/scripts/changed-files.sh" <<< 'docs/page.md' > "$capture"
assert_equal 0 "$?"
read_capture cli_output "$capture"
assert_equal true "$cli_output"
bash "$root/scripts/changed-files.sh" --path-scopes <<< 'CHANGELOG.md' > "$capture"
assert_equal 0 "$?"
read_capture cli_output "$capture"
assert_equal release-offline "$cli_output"

# Local --changed-from applies the same path scopes as CI.
check_gate_selection() {
    local paths="$1" gate
    shift
    changed_paths="$paths"
    inspection_status=0
    run_case --changed-from main
    assert_equal 0 "$status"
    assert_contains "$output" 'PASS windows'
    assert_contains "$output" 'PASS docs'
    assert_contains "$output" 'PASS aislop'
    for gate in preflight-tests build-script aislop-tests coverage-child coverage-status generate-test-report release-offline init-pester sync; do
        if [[ " $* " == *" $gate "* ]]; then
            assert_contains "$output" "PASS $gate"
        else
            assert_contains "$output" "SKIP $gate: changed paths exercise none of its inputs"
        fi
    done
}
check_gate_selection 'MFTLib/Index/FileIndex.cs'
check_gate_selection $'MFTLib/Index/FileIndex.cs\ndocs/page.md'
check_gate_selection 'scripts/ci-aislop.ps1' aislop-tests coverage-child
check_gate_selection 'init.bat' init-pester
check_gate_selection 'scripts/sync_consumers.sh' coverage-child sync
check_gate_selection 'scripts/consumer_inputs.sh' coverage-child sync
check_gate_selection 'scripts/consumer_inputs.txt' sync
check_gate_selection 'scripts/expected_consumers.txt' sync
check_gate_selection 'scripts/expected_consumers.sh' coverage-child sync
check_gate_selection 'scripts/test-release-offline.sh' coverage-child release-offline
check_gate_selection 'tools/ci-preflight.sh' preflight-tests build-script aislop-tests coverage-child coverage-status generate-test-report release-offline init-pester sync
check_gate_selection 'unknown.txt' preflight-tests build-script aislop-tests coverage-child coverage-status generate-test-report release-offline init-pester sync
for case_paths in 'scripts/init.tests.ps1' 'init.ps1' 'scripts/windows-tools.ps1'; do
    changed_paths="$case_paths"
    inspection_status=0
    run_case --changed-from main
    assert_contains "$output" 'PASS init-pester'
done
changed_paths='MFTLib/Index/FileIndex.cs'
inspection_status=0
run_case --changed-from main
assert_contains "$output" 'SKIP init-pester: changed paths exercise none of its inputs'
changed_paths='CHANGELOG.md'
run_case --changed-from main
assert_equal 0 "$status"
assert_contains "$output" 'SKIP windows: workflow docs-only/pin-only filter'
assert_contains "$output" 'PASS release-offline'
changed_paths='docs/Example.csproj'
run_case --changed-from main
assert_equal 0 "$status"
assert_contains "$output" 'SKIP windows: workflow docs-only/pin-only filter'
assert_contains "$output" 'PASS build-script'
assert_contains "$output" 'SKIP aislop-tests: changed paths exercise none of its inputs'
changed_paths='MFTLib/Code.cs'
for selection in all only; do
    if [[ "$selection" == all ]]; then run_case --all; else run_case --only build-script; fi
    assert_contains "$output" 'PASS build-script'
done

# A sourceable classifier must not inherit case-insensitive matching. The subshell keeps nocasematch and the
# re-sourced classifier out of this shell.
decision="$(
    shopt -s nocasematch
    source "$root/scripts/changed-files.sh" || exit 2
    changed_files_skip_build <<< 'Docs/page.md'
)"
assert_equal 0 "$?"
assert_equal false "$decision"
inspection_status=1
changed_paths='docs/page.md'
run_case --changed-from missing-reference
assert_contains "$output" 'changed-file inspection failed; running all gates'
assert_contains "$output" 'PASS windows'
assert_contains "$output" 'PASS build-script'
assert_contains "$output" 'PASS init-pester'

preflight_platform() { printf 'linux'; }
inspection_status=0
changed_paths='README.md'
run_case --changed-from main
assert_equal 0 "$status"
for gate in linux-package-build linux-package-check linux-package-smoke; do
    assert_contains "$output" "SKIP $gate: workflow docs-only/pin-only filter"
done
changed_paths=$'README.md\ntools/coverage_decrease.py'
run_case --changed-from main
assert_equal 0 "$status"
for gate in linux-package-build linux-package-check linux-package-smoke; do
    assert_contains "$output" "PASS $gate"
done
failing_gate=linux-package-tests
run_case --only linux-package
assert_equal 1 "$status"
assert_contains "$output" 'FAIL linux-package-tests'
assert_contains "$output" 'PASS linux-package-build'
failing_gate=''
failing_gate=linux-package-build
run_case --all
assert_equal 1 "$status"
assert_contains "$output" 'FAIL linux-package-build'
assert_contains "$output" 'PASS linux-package-check'
assert_contains "$output" 'PASS linux-package-smoke'
failing_gate=''
run_case --all
assert_equal 0 "$status"
assert_contains "$output" 'PASS generate-test-report'
assert_contains "$output" 'SKIP windows: requires windows (host linux)'
assert_contains "$output" 'SKIP windows-package-smoke: requires windows (host linux)'
assert_contains "$output" 'SKIP coverage-child: requires windows (host linux)'
assert_contains "$output" 'SKIP aislop: requires windows (host linux)'
assert_contains "$output" 'PASS linux-package-build'
assert_contains "$output" 'PASS linux-package-check'
assert_contains "$output" 'PASS linux-package-smoke'
run_case --only init
assert_equal 0 "$status"
assert_contains "$output" 'PASS init-linux'
assert_contains "$output" 'SKIP init-pester: requires windows (host linux)'
run_case --only linux
assert_contains "$output" 'PASS init-linux'
assert_contains "$output" 'PASS linux'

run_case --only scripts
assert_equal 0 "$status"
assert_contains "$output" 'SKIP script-syntax: requires windows (host linux)'
assert_contains "$output" 'SKIP script-syntax-tests: requires windows (host linux)'

# The scenarios below run the real executor in this shell and double only the external launchers it calls.
# restore_harness_doubles removes the launcher doubles before anything later starts a real bash.
use_real_executor() {
    preflight_execute() { real_preflight_execute "$@"; }
}
restore_harness_doubles() {
    unset -f pwsh python3 bash dotnet
    preflight_execute() {
        printf 'EXECUTED %s\n' "$1"
        [[ "$1" != "${failing_gate:-}" ]]
    }
    preflight_platform() { printf 'linux'; }
}

for dispatch_gate in build-script generate-test-report; do
    case "$dispatch_gate" in
        build-script) command='-NoProfile -File scripts/build-windows.tests.ps1' ;;
        generate-test-report) command='-B tools/test_generate_test_report.py' ;;
    esac
    for dispatch_selection in only all; do
        use_real_executor
        preflight_platform() { printf 'windows'; }
        pwsh() {
            printf 'INVOKED %s\n' "$*"
            if [[ "$dispatch_gate" == build-script && "$*" == "$command" ]]; then
                [[ "$#" -eq 3 ]] || return 97
                return 23
            fi
            return 0
        }
        python3() {
            printf 'INVOKED %s\n' "$*"
            if [[ "$dispatch_gate" == generate-test-report && "$*" == "$command" ]]; then
                [[ "$#" -eq 2 ]] || return 97
                return 23
            fi
            return 0
        }
        bash() { printf 'INVOKED %s\n' "$*"; }
        dotnet() { printf 'INVOKED %s\n' "$*"; }
        if [[ "$dispatch_selection" == only ]]; then
            preflight_main --only "$dispatch_gate" > "$capture"
        else
            preflight_main --all > "$capture"
        fi
        status=$?
        restore_harness_doubles
        read_capture output "$capture"
        assert_equal 1 "$status"
        assert_contains "$output" "INVOKED $command"
        assert_contains "$output" "FAIL $dispatch_gate: exit 23"
        if [[ "$dispatch_gate" == build-script ]]; then
            assert_contains "$output" 'INVOKED -NoProfile -File scripts/ci-aislop.tests.ps1'
            assert_contains "$output" 'INVOKED -NoProfile -File scripts/test-native-coverage-elevated.ps1'
        fi
        if [[ "$dispatch_selection" == all ]]; then
            count_exact_lines "$output" 'INVOKED -NoProfile -File scripts/test-query-instrumentation.ps1'
            assert_equal 1 "$line_count"
            assert_contains "$output" 'INVOKED -NoProfile -File scripts/smoke-package-windows.ps1'
        fi
    done
done

for scenario in success coverage-failure companion-failure; do
    use_real_executor
    preflight_platform() { printf 'windows'; }
    pwsh() {
        printf 'INVOKED %s\n' "$*"
        case "$scenario:$*" in
            'coverage-failure:'*'scripts/run-tests.ps1'*) return 19 ;;
            'companion-failure:'*'scripts/test-query-instrumentation.ps1'*) return 29 ;;
        esac
        return 0
    }
    dotnet() { return 0; }
    preflight_main --only windows > "$capture"
    status=$?
    restore_harness_doubles
    read_capture output "$capture"
    assert_contains "$output" 'INVOKED -NoProfile -File scripts/run-tests.ps1'
    if [[ "$output" == *'scripts/run-coverage.ps1'* ]]; then
        printf 'FAIL: the windows gate ran the nightly coverage script\n' >&2
        failures=$((failures + 1))
    fi
    if [[ "$scenario" == coverage-failure ]]; then
        assert_equal 1 "$status"
        assert_contains "$output" 'FAIL windows: exit 19'
        if [[ "$output" == *'scripts/test-query-instrumentation.ps1'* ]]; then
            printf 'FAIL: companion ran after Windows coverage failure\n' >&2
            failures=$((failures + 1))
        fi
    elif [[ "$scenario" == companion-failure ]]; then
        assert_equal 1 "$status"
        count_exact_lines "$output" 'INVOKED -NoProfile -File scripts/test-query-instrumentation.ps1'
        assert_equal 1 "$line_count"
        assert_contains "$output" 'FAIL windows: exit 29'
    else
        assert_equal 0 "$status"
        count_exact_lines "$output" 'INVOKED -NoProfile -File scripts/test-query-instrumentation.ps1'
        assert_equal 1 "$line_count"
        assert_contains "$output" 'PASS windows'
    fi
done

for scenario in success coverage-failure companion-failure; do
    use_real_executor
    preflight_platform() { printf 'linux'; }
    bash() {
        printf 'INVOKED bash %s\n' "$*"
        [[ "$scenario" != coverage-failure && ( "$*" != *--query-instrumentation-only* || "$scenario" != companion-failure ) ]]
    }
    dotnet() { return 0; }
    preflight_main --only linux-coverage > "$capture"
    status=$?
    restore_harness_doubles
    read_capture output "$capture"
    assert_contains "$output" 'INVOKED bash scripts/coverage-linux.sh'
    if [[ "$scenario" == coverage-failure ]]; then
        assert_equal 1 "$status"
        if [[ "$output" == *--query-instrumentation-only* ]]; then
            printf 'FAIL: companion ran after Linux coverage failure\n' >&2
            failures=$((failures + 1))
        fi
    elif [[ "$scenario" == companion-failure ]]; then
        assert_equal 1 "$status"
        assert_contains "$output" 'INVOKED bash scripts/coverage-linux.sh --query-instrumentation-only'
        assert_contains "$output" 'FAIL linux-coverage: exit 1'
    else
        assert_equal 0 "$status"
        assert_contains "$output" 'INVOKED bash scripts/coverage-linux.sh --query-instrumentation-only'
        assert_contains "$output" 'PASS linux-coverage'
    fi
done

# The pull request gates run without full coverage and keep the query companion.
for platform_name in windows linux; do
    use_real_executor
    preflight_platform() { printf '%s' "$platform_name"; }
    bash() { printf 'INVOKED bash %s\n' "$*"; }
    pwsh() { printf 'INVOKED pwsh %s\n' "$*"; }
    python3() { printf 'INVOKED python3 %s\n' "$*"; }
    dotnet() { return 0; }
    { preflight_main --only "$platform_name"; preflight_main --all; } > "$capture"
    restore_harness_doubles
    read_capture output "$capture"
    if [[ "$platform_name" == windows ]]; then
        assert_contains "$output" 'INVOKED pwsh -NoProfile -File scripts/run-tests.ps1'
    else
        assert_contains "$output" 'INVOKED bash scripts/run-tests-linux.sh
INVOKED bash scripts/coverage-linux.sh --query-instrumentation-only --release-native'
    fi
    assert_contains "$output" 'SKIP nightly-coverage: runs only when named'
    count_lines_containing "$output" 'scripts/run-coverage.ps1'
    assert_equal 0 "$line_count"
    count_lines_containing "${output//scripts\/coverage-linux.sh --query-instrumentation-only --release-native/}" 'scripts/coverage-linux.sh'
    assert_equal 0 "$line_count"
done
use_real_executor
preflight_platform() { printf 'windows'; }
pwsh() { printf 'INVOKED pwsh %s\n' "$*"; }
preflight_main --only windows-coverage > "$capture"
status=$?
restore_harness_doubles
read_capture output "$capture"
assert_equal 0 "$status"
assert_contains "$output" 'INVOKED pwsh -NoProfile -File scripts/run-coverage.ps1 -NonInteractive'
assert_contains "$output" 'PASS windows-coverage'

for scenario in success build-failure scan-failure; do
    use_real_executor
    preflight_platform() { printf 'windows'; }
    pwsh() {
        printf 'INVOKED %s\n' "$*"
        case "$scenario:$*" in
            'build-failure:'*'scripts/build-windows.ps1'*) return 23 ;;
            'scan-failure:'*'scripts/ci-aislop.ps1'*) return 17 ;;
        esac
        return 0
    }
    preflight_main --only aislop > "$capture"
    status=$?
    restore_harness_doubles
    read_capture output "$capture"
    assert_contains "$output" 'INVOKED -NoProfile -File scripts/build-windows.ps1'
    if [[ "$scenario" == build-failure ]]; then
        assert_equal 1 "$status"
        assert_contains "$output" 'FAIL aislop: exit 23'
        if [[ "$output" == *'INVOKED -NoProfile -File scripts/ci-aislop.ps1'* ]]; then
            printf 'FAIL: scanner ran after build failure\n' >&2
            failures=$((failures + 1))
        fi
    else
        assert_contains "$output" 'INVOKED -NoProfile -File scripts/ci-aislop.ps1'
        calls=''
        while IFS= read -r line; do
            [[ "$line" == 'INVOKED '* ]] && calls+="${calls:+$'\n'}$line"
        done <<< "$output"
        assert_equal $'INVOKED -NoProfile -File scripts/build-windows.ps1\nINVOKED -NoProfile -File scripts/ci-aislop.ps1' "$calls"
        if [[ "$scenario" == scan-failure ]]; then
            assert_equal 1 "$status"
            assert_contains "$output" 'FAIL aislop: exit 17'
        else
            assert_equal 0 "$status"
            assert_contains "$output" 'PASS aislop'
        fi
    fi
done

use_real_executor
preflight_platform() { printf 'linux'; }
bash() {
    printf 'INVOKED bash %s\n' "$*"
    return 1
}
preflight_main --only init > "$capture"
status=$?
restore_harness_doubles
read_capture output "$capture"
assert_equal 1 "$status"
assert_contains "$output" 'INVOKED bash scripts/init.tests.sh'
assert_contains "$output" 'FAIL init-linux: exit 1'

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

# Exercise the real local input adapter, replacing only its Git boundary.
for scenario in allowed untracked-source diff-failure untracked-failure; do
    : > "$git_log"
    preflight_changed_paths() { real_preflight_changed_paths "$@"; }
    preflight_platform() { printf 'windows'; }
    preflight_execute() { printf 'EXECUTED %s\n' "$1"; }
    git() {
        printf '%s\n' "$*" >> "$git_log"
        case "$1" in
            diff)
                printf 'docs/tracked.md\n'
                [[ "$scenario" != diff-failure ]] ;;
            ls-files)
                if [[ "$scenario" == untracked-source ]]; then
                    printf 'new.cs\n'
                else
                    printf 'docs/untracked.md\n'
                fi
                [[ "$scenario" != untracked-failure ]] ;;
            *) printf 'Unexpected git command: %s\n' "$*" >&2; return 97 ;;
        esac
    }
    preflight_main --changed-from main > "$capture"
    assert_equal 0 "$?"
    unset -f git
    read_capture output "$capture"
    if [[ "$scenario" == allowed ]]; then
        assert_contains "$output" 'SKIP windows: workflow docs-only/pin-only filter'
    else
        assert_contains "$output" 'PASS windows'
    fi
    if [[ "$scenario" == diff-failure ]]; then
        read_capture git_calls "$git_log"
        assert_equal 'diff --no-renames --name-only main --' "$git_calls"
    else
        read_capture git_calls "$git_log"
        assert_equal $'diff --no-renames --name-only main --\nls-files --others --exclude-standard' "$git_calls"
    fi
    if [[ "$scenario" == *failure ]]; then
        assert_contains "$output" 'changed-file inspection failed; running all gates'
    fi
done

# Real Git on purpose, no doubles: a pin-only branch that is behind its base reads as pin-only, and base-side paths never count.
# The bare origin and the shallow clone model the runner checkout; the base advances after the branch point.
merge_base_root="$scratch/merge-base"
mkdir -p "$merge_base_root"
git_identity=(-c user.name=ci-test -c user.email=ci-test@example.invalid -c commit.gpgsign=false)
git init -q --bare -b main "$merge_base_root/origin.git"
git clone -q "$merge_base_root/origin.git" "$merge_base_root/work" 2> /dev/null
mkdir -p "$merge_base_root/work/.aislop"
printf 'old\n' > "$merge_base_root/work/.aislop/fork-commit"
printf 'one\n' > "$merge_base_root/work/README.md"
git -C "$merge_base_root/work" add -A
git -C "$merge_base_root/work" "${git_identity[@]}" commit -q -m base
git -C "$merge_base_root/work" push -q origin main 2> /dev/null
git -C "$merge_base_root/work" checkout -q -b bump
printf 'new\n' > "$merge_base_root/work/.aislop/fork-commit"
git -C "$merge_base_root/work" "${git_identity[@]}" commit -q -am bump
git -C "$merge_base_root/work" push -q origin bump 2> /dev/null
git -C "$merge_base_root/work" checkout -q main
printf 'two\n' > "$merge_base_root/work/base-side.cs"
git -C "$merge_base_root/work" add -A
git -C "$merge_base_root/work" "${git_identity[@]}" commit -q -m 'base moves ahead'
git -C "$merge_base_root/work" push -q origin main 2> /dev/null
git clone -q --depth=1 --branch bump "file://$merge_base_root/origin.git" "$merge_base_root/runner" 2> /dev/null
# The subshell keeps the cd and the re-sourced detector out of this shell.
behind_paths="$(
    cd "$merge_base_root/runner" || exit 2
    GITHUB_BASE_REF=main
    source "$root/scripts/ci-changed-files.sh" || exit 2
    ci_changed_paths 2> /dev/null
)"
assert_equal '.aislop/fork-commit' "$behind_paths"
changed_files_pin_only <<< "$behind_paths" > "$capture"
read_capture decision "$capture"
assert_equal true "$decision"

# The workflow checks below parse test.yml with builtins: each helper sets a global instead of printing, so no
# command substitution or awk, grep or sed process is needed. The file is re-read on every call because the negative
# cases rewrite the copy under $root.

# Sets workflow_block to the lines of job $1 (from its header to the next job header), without carriage returns.
workflow_job() {
    local requested="$1" line selected=false
    local -a lines
    workflow_block=''
    mapfile -t lines < "$root/.gitea/workflows/test.yml"
    for line in "${lines[@]}"; do
        line="${line%$'\r'}"
        if [[ "$line" =~ ^\ \ [a-z][a-z-]*:$ ]]; then
            selected=false
            [[ "$line" == "  $requested:" ]] && selected=true
        fi
        if [[ "$selected" == true ]]; then workflow_block+="$line"$'\n'; fi
    done
    workflow_block="${workflow_block%"${workflow_block##*[!$'\n']}"}"
}
# Sets line_count to the number of lines of $1 that match the extended regular expression $2 (grep -E -c).
count_lines_matching() {
    local line
    line_count=0
    while IFS= read -r line; do
        [[ "$line" =~ $2 ]] && line_count=$((line_count + 1))
    done <<< "$1"
}
# Sets file_text to the contents of the file $1.
read_file() { read_capture file_text "$1"; }

workflow_job windows
block="$workflow_block"
prefix="${block%%      - name: Determine changed files*}"
assert_contains "$prefix" 'run: pwsh -NoProfile -File scripts/test-script-syntax.ps1'
assert_contains "$prefix" 'run: pwsh -NoProfile -File scripts/script-syntax.tests.ps1'
# Step-level guards only: the job-level WINDOWS_CI switch sits at four spaces and is allowed.
count_lines_matching "$prefix" '^      (- |  )if:'
assert_equal 0 "$line_count"
workflow_job linux-package
block="$workflow_block"
assert_contains "$block" 'run: bash scripts/check-linux-native.tests.sh'
for job in windows linux linux-package; do
    workflow_job "$job"
    block="$workflow_block"
    count_lines_containing "$block" 'id: changed-files'
    assert_equal 1 "$line_count"
    package_scope=''
    [[ "$job" == linux-package ]] && package_scope=" && steps.changed-files.outputs.run_linux_package_build != 'false'"
    assert_contains "$block" "id: native-cache
        continue-on-error: true
        if: steps.changed-files.outputs.skip_build != 'true'$package_scope
        uses: ./.gitea/actions/native-build-cache"
    count_lines_containing "$block" 'bash scripts/ci-changed-files.sh'
    assert_equal 1 "$line_count"
    for obsolete in 'check_files()' 'git fetch' 'git diff' '-notmatch'; do
        count_lines_containing "$block" "$obsolete"
        assert_equal 0 "$line_count"
    done
done
# The nightly coverage jobs have no changed-files detector: a scheduled run never filters paths.
for job in windows-coverage linux-coverage; do
    workflow_job "$job"
    count_lines_containing "$workflow_block" 'changed-files'
    assert_equal 0 "$line_count"
    assert_contains "$workflow_block" "id: native-cache
        continue-on-error: true
        uses: ./.gitea/actions/native-build-cache"
done
workflow_job windows-coverage
assert_contains "$workflow_block" "\$coverageArguments = @('-NonInteractive')"
assert_contains "$workflow_block" "-TargetScript 'scripts/run-coverage.ps1'"
assert_contains "$workflow_block" "-StandardErrorPath 'MFTLib.Tests/coverage-run.stderr.log' -Heartbeat
          exit \$LASTEXITCODE"
# The native step measures every non-admin test (not the smoke selection) and uploads the Cobertura file the floor reads.
assert_contains "$workflow_block" "'-TestFilter', 'TestCategory!=RequiresAdmin')"
assert_contains "$workflow_block" "-StandardErrorPath 'MFTLib.Tests/native-coverage.stderr.log'
          exit \$LASTEXITCODE"
count_lines_containing "$workflow_block" 'DumpParseNativeTests'
assert_equal 0 "$line_count"
assert_contains "$workflow_block" 'native-coverage.cobertura.xml'
# The nightly Debug job: one native and managed Debug build, the full non-admin selection (DumpFile included, no
# Smoke, class or category exclusion beyond RequiresAdmin), no coverage instrumentation and no changed-files detector.
workflow_job windows-debug
count_lines_containing "$workflow_block" 'changed-files'
assert_equal 0 "$line_count"
assert_contains "$workflow_block" 'runs-on: windows-latest'
assert_contains "$workflow_block" '& "$env:GITHUB_WORKSPACE/scripts/build-windows.ps1" -Configuration Debug'
count_lines_containing "$workflow_block" 'build-windows.ps1'
assert_equal 1 "$line_count"
assert_contains "$workflow_block" "dotnet test MFTLib.Tests/MFTLib.Tests.csproj -c Debug -p:Platform=x64 --no-build \`
            --filter 'TestCategory!=RequiresAdmin' --blame-hang-timeout 15m -p:CollectCoverage=false"
for forbidden in 'TestCategory=Smoke' 'TestCategory!=DumpFile' 'FullyQualifiedName' 'CollectCoverage=true'; do
    count_lines_containing "$workflow_block" "$forbidden"
    assert_equal 0 "$line_count"
done
# The Debug InspectCode pass reads the Debug build, scopes to the aislop project lists and fails on in-scope findings.
assert_contains "$workflow_block" "--swea --no-build --no-updates '--properties=Configuration=Debug;Platform=x64' \"--project=\$projects\""
assert_contains "$workflow_block" "if: always() && steps.debug-build.outcome == 'success'"
assert_contains "$workflow_block" "\$document = [xml] (Get-Content -Raw -LiteralPath \$report)"
read_file "$root/.aislop/config.yml"
assert_contains "$file_text" 'jbProjects: "MFTLib;MFTLib.Tests;SampleProgram.Direct;SampleProgram.Watch;Benchmark;MFTLibTestExtensions;VolumeAccuracy"'
assert_contains "$file_text" 'jbProjects: "MFTLibNative;NativeParseDemo"'
assert_contains "$workflow_block" "\$projects = 'MFTLib;MFTLib.Tests;SampleProgram.Direct;SampleProgram.Watch;Benchmark;MFTLibTestExtensions;VolumeAccuracy;MFTLibNative;NativeParseDemo'"
workflow_job linux-coverage
assert_contains "$workflow_block" "run: bash scripts/coverage-linux.sh \${{"
assert_contains "$workflow_block" 'run: bash scripts/coverage-linux.sh --query-instrumentation-only'
workflow_job windows
assert_contains "$workflow_block" "\$testArguments = @('-NoProfile', '-File', 'scripts/run-tests.ps1')"
for forbidden in run-coverage.ps1 native-coverage.ps1 reportgenerator; do
    count_lines_containing "$workflow_block" "$forbidden"
    assert_equal 0 "$line_count"
done
workflow_job linux
assert_contains "$workflow_block" "run: bash scripts/run-tests-linux.sh \${{"
assert_contains "$workflow_block" 'run: bash scripts/coverage-linux.sh --query-instrumentation-only --release-native'
count_lines_containing "$workflow_block" 'run: bash scripts/coverage-linux.sh'
assert_equal 1 "$line_count"
# The five native cache steps share one composite action; both inner steps fail open and the restore needs a key.
read_file "$root/.gitea/actions/native-build-cache/action.yml"
assert_contains "$file_text" 'id: native-key
      continue-on-error: true
      shell: bash'
assert_contains "$file_text" 'run: bash scripts/native-build-cache-key.sh "$NATIVE_CACHE_FLAVOR"'
assert_contains "$file_text" "id: native-cache
      continue-on-error: true
      if: steps.native-key.outcome == 'success' && steps.native-key.outputs.key != ''
      uses: actions/cache@v4"
count_lines_containing "$file_text" 'restore-keys:'
assert_equal 0 "$line_count"
read_file "$root/.gitea/workflows/test.yml"
count_lines_containing "$file_text" 'uses: ./.gitea/actions/native-build-cache'
assert_equal 5 "$line_count"
count_lines_containing "$file_text" 'actions/cache@'
assert_equal 0 "$line_count"
read_file "$root/.gitea/workflows/test.yml"
count_lines_containing "$file_text" 'path: ~/.nuget/packages'
assert_equal 0 "$line_count"
# Every step after a job's detector is guarded: tooling self-tests by their own run_<scope> output, everything
# else (build, coverage, package, upload, status) by skip_build. Upload and status steps also run always().
# Appends one "name: guard" line to step_guard_lines for a step seen after the detector.
append_step_guard() {
    local name="$1" condition="$2" guard=unguarded
    local run_guard="steps\\.changed-files\\.outputs\\.(run_[a-z_]+) != 'false'"
    [[ -n "$name" && "$3" == true ]] || return 0
    if [[ "$condition" == *"steps.changed-files.outputs.skip_build != 'true'"* ]]; then
        guard=skip_build
    elif [[ "$condition" == "        if: steps.changed-files.outputs.pin_only != 'true' && steps.changed-files.outputs.verified_run == ''" ]]; then
        guard=pin_only
    elif [[ "$condition" =~ $run_guard ]]; then
        guard="${BASH_REMATCH[1]}"
        if [[ "$condition" != "        if: steps.changed-files.outputs.$guard != 'false'" ]]; then guard="invalid $condition"; fi
    fi
    if [[ "$name" =~ ^(Upload|Post\ advisory\ coverage\ status) && "$condition" != *'always()'* ]]; then guard+=' without always()'; fi
    step_guard_lines+="$name: $guard"$'\n'
}
# Sets step_guard_lines to one "name: guard" line per step after job $1's detector.
step_guards() {
    local line name='' condition='' seen=false
    step_guard_lines=''
    workflow_job "$1"
    while IFS= read -r line; do
        if [[ "$line" == '      - '* ]]; then
            append_step_guard "$name" "$condition" "$seen"
            name=''
            condition=''
        fi
        if [[ "$line" == '      - name: '* ]]; then name="${line:14}"; fi
        if [[ "$line" == '        id: changed-files'* ]]; then seen=true; fi
        if [[ "$line" == '        if: '* ]]; then condition="$line"; fi
        if [[ "$line" == '      - name: Determine changed files'* ]]; then name=''; fi
    done <<< "$workflow_block"
    append_step_guard "$name" "$condition" "$seen"
    step_guard_lines="${step_guard_lines%$'\n'}"
}
# Sets unemitted_guard_lines to the step guards of job $1 that name an output the detector did not emit.
unemitted_guards() {
    local line guard
    unemitted_guard_lines=''
    step_guards "$1"
    while IFS= read -r line; do
        guard="${line##*: }"
        if [[ $'\n'"$emitted_outputs" != *$'\n'"$guard="* ]]; then unemitted_guard_lines+="$line"$'\n'; fi
    done <<< "$step_guard_lines"
    unemitted_guard_lines="${unemitted_guard_lines%"${unemitted_guard_lines##*[!$'\n']}"}"
}
step_guards windows
assert_equal 'Setup MSBuild: skip_build
Test the CI preflight dispatcher: run_preflight_tests
Test Windows build script: run_build_script
Test init.ps1 in process (Pester): run_init_pester
Test pinned aislop checkout gate: run_aislop_tests
Test coverage status guard: run_coverage_status
Test shared coverage child runner: run_coverage_child
Test offline release guards: run_release_offline
Test benchmark report tooling: run_benchmark_report
Cache the native build output: skip_build
Run tests: skip_build
Run query instrumentation tests: skip_build
Smoke Windows NuGet native resolution: skip_build
Post advisory coverage status: skip_build
Upload pull request coverage artifact: skip_build
Verify Windows build leaves tracked files clean: skip_build
Verify post-clean initialization (destructive): skip_build' "$step_guard_lines"
step_guards linux
assert_equal 'Test the consumer sync script: run_sync
Test the CI preflight dispatcher: run_preflight_tests
Test the native build cache: run_native_build_cache
Test the benchmark report workflow: run_benchmark_report
Test summary report generator: run_generate_test_report
Test the coverage decrease tool: run_generate_test_report
Test the coverage floor tool: run_generate_test_report
Test the coverage combiner: run_generate_test_report
Test the nightly alert script: run_nightly_alert
Test the verified-tree lookup: run_verified_tree
Test the added-lines report script: run_added_lines
Test Linux init: run_init
Verify Linux init Release x64 output: run_init
Cache the native Release library: skip_build
Fetch pinned timing reporter: skip_build
Stamp job start: skip_build
Run tests: skip_build
Write test timings even if tests failed: skip_build
Upload test timings: skip_build
Run query instrumentation tests: skip_build' "$step_guard_lines"
workflow_job linux
block="$workflow_block"
assert_contains "$block" "TIMING_REPORT_SHA: \${{ vars.TIMING_REPORT_SHA }}
        run: bash scripts/ci-changed-files.sh"
assert_contains "$block" "id: timing_fetch
        if: github.event_name == 'push' && github.ref == 'refs/heads/main' && steps.changed-files.outputs.skip_build != 'true'
        continue-on-error: true"
assert_contains "$block" "REPORTER_SHA: \${{ vars.TIMING_REPORT_SHA }}"
assert_contains "$block" "id: timing_start
        if: steps.timing_fetch.outcome == 'success' && steps.changed-files.outputs.skip_build != 'true'"
assert_contains "$block" "id: timing_report
        if: always() && steps.timing_start.outcome == 'success' && steps.changed-files.outputs.skip_build != 'true'"
assert_contains "$block" "JOB_CONTEXT: \${{ github.workflow }} / linux (\${{ github.event_name }})"
assert_contains "$block" '--artifact-dir TestResults/linux'
assert_contains "$block" "--trx-glob 'tests.trx'"
assert_contains "$block" "if: always() && steps.timing_report.outcome == 'success' && steps.changed-files.outputs.skip_build != 'true'
        uses: ChristopherHX/gitea-upload-artifact@81f940d004763f986ba3582c007fd842dd5cb0d7
        with:
          name: ci-timings-linux"
step_guards linux-package
assert_equal 'Test Linux native acceptance checks: run_linux_package_tests
Cache the native Release library: skip_build
Build the Release library and run the managed Smoke tier: skip_build
Check the library: skip_build
Smoke test the package: skip_build
Upload library artifact: skip_build' "$step_guard_lines"
# The docs job checks documentation and agent instructions, so a docs-only change keeps it; only the aislop pin
# file alone skips it. Its detector step is the single runner of the classifier.
workflow_job docs
block="$workflow_block"
count_lines_containing "$block" 'id: changed-files'
assert_equal 1 "$line_count"
count_lines_containing "$block" 'bash scripts/ci-changed-files.sh'
assert_equal 1 "$line_count"
step_guards docs
assert_equal 'Restore, build and run agent instruction tests (managed only): pin_only' "$step_guard_lines"
# A reused main-push tree skips the docs job's test step; the Windows post-clean steps run on main either way.
assert_contains "$block" "if: steps.changed-files.outputs.pin_only != 'true' && steps.changed-files.outputs.verified_run == ''"
workflow_job windows
block="$workflow_block"
assert_contains "$block" "- name: Setup MSBuild
        if: steps.changed-files.outputs.skip_build != 'true' || steps.changed-files.outputs.verified_run != ''"
assert_contains "$block" "if: github.event_name == 'push' && github.ref == 'refs/heads/main' && (steps.changed-files.outputs.skip_build != 'true' || steps.changed-files.outputs.verified_run != '')"
# The package job's build and checks are scoped on pull requests by the linux-package-build path scope.
workflow_job linux-package
block="$workflow_block"
count_lines_containing "$block" "steps.changed-files.outputs.skip_build != 'true' && steps.changed-files.outputs.run_linux_package_build != 'false'"
assert_equal 5 "$line_count"
count_lines_containing "$block" 'steps.changed-files.outputs.skip_build'
assert_equal 5 "$line_count"
for job in windows linux linux-package docs; do
    unemitted_guards "$job"
    assert_equal '' "$unemitted_guard_lines"
done
# Writes the negative copy of the workflow under $root: the real workflow with one edit applied.
write_negative_workflow() {
    local edit="$1" job="${2:-}" line replaced=false next=false
    local -a lines edited=()
    mapfile -t lines < "$real_root/.gitea/workflows/test.yml"
    for line in "${lines[@]}"; do
        if [[ "$next" == true ]]; then
            # The line after the job header: its job-level condition, if it has one.
            next=false
            if [[ "$line" == '    if: '* ]]; then
                case "$edit" in
                    job-true) line='    if: true' ;;
                    job-nightly) line="    if: vars.NIGHTLY_CI != 'off'" ;;
                    job-delete) continue ;;
                esac
            fi
            edited+=("$line")
            continue
        fi
        case "$edit" in
            first-skip-build-true)
                if [[ "$replaced" == false && "$line" == "        if: steps.changed-files.outputs.skip_build != 'true' || steps.changed-files.outputs.verified_run != ''" ]]; then
                    line='        if: true'
                    replaced=true
                fi ;;
            drop-always) line="${line/"always() && "/}" ;;
            rename-run-output) line="${line/"outputs.run_build_script "/"outputs.run_build_scripts "}" ;;
            false-and-guard)
                line="${line/"if: steps.changed-files.outputs.run_build_script"/"if: false && steps.changed-files.outputs.run_build_script"}" ;;
            drop-event-filter) line="${line/" && (github.event_name == 'pull_request' || github.event_name == 'push')"/}" ;;
            job-*) [[ "$line" == "  $job:" ]] && next=true ;;
        esac
        edited+=("$line")
    done
    printf '%s\n' "${edited[@]}" > "$root/.gitea/workflows/test.yml"
}
real_root="$root"
mkdir -p "$scratch/negative/.gitea/workflows"
root="$scratch/negative"
write_negative_workflow first-skip-build-true
step_guards windows
assert_equal 'Setup MSBuild: unguarded' "${step_guard_lines%%$'\n'*}"
write_negative_workflow drop-always
step_guards linux
upload_guards=''
while IFS= read -r line; do
    [[ "$line" == Upload* ]] && upload_guards+="${upload_guards:+$'\n'}$line"
done <<< "$step_guard_lines"
assert_equal 'Upload test timings: skip_build without always()' "$upload_guards"
step_guards windows
post_guards=''
while IFS= read -r line; do
    [[ "$line" == Post* ]] && post_guards+="${post_guards:+$'\n'}$line"
done <<< "$step_guard_lines"
assert_equal 'Post advisory coverage status: skip_build without always()' "$post_guards"
write_negative_workflow rename-run-output
unemitted_guards windows
assert_equal 'Test Windows build script: run_build_scripts' "$unemitted_guard_lines"
write_negative_workflow false-and-guard
unemitted_guards windows
assert_equal "Test Windows build script: invalid         if: false && steps.changed-files.outputs.run_build_script != 'false'" "$unemitted_guard_lines"
root="$real_root"
workflow_job windows
block="$workflow_block"
assert_contains "$block" "- name: Run tests
        id: run-tests
        if: steps.changed-files.outputs.skip_build != 'true'
        shell: pwsh
        env:
          NATIVE_CACHE_HIT: \${{ steps.native-cache.outputs.outcome == 'success' && steps.native-cache.outputs.cache-hit == 'true' }}
          NO_COVERAGE: \${{ github.event_name == 'push' && github.ref == 'refs/heads/main' }}
        run: |
          \$testArguments = @('-NoProfile', '-File', 'scripts/run-tests.ps1')
          if (\$env:NATIVE_CACHE_HIT -eq 'true') { \$testArguments += '-NativeOutputSupplied' }
          if (\$env:NO_COVERAGE -eq 'true') { \$testArguments += '-NoCoverage' }
          & pwsh @testArguments
          exit \$LASTEXITCODE"
assert_contains "$block" "- name: Post advisory coverage status
        if: always() && steps.changed-files.outputs.skip_build != 'true' && (github.event_name == 'pull_request' || (github.event_name == 'push' && startsWith(github.ref, 'refs/heads/pr-crew/merge-train/')))
        continue-on-error: true"
assert_contains "$block" "- name: Upload pull request coverage artifact
        if: always() && github.event_name == 'pull_request' && steps.changed-files.outputs.skip_build != 'true'
        continue-on-error: true"
assert_contains "$block" 'run: bash scripts/ci-preflight.tests.sh'
assert_contains "$block" 'run: pwsh -NoProfile -File scripts/test-init-pester.ps1'
assert_contains "$block" "if (\$LASTEXITCODE -ne 0) { exit \$LASTEXITCODE }"
assert_contains "$block" "- name: Verify Windows build leaves tracked files clean
        if: steps.changed-files.outputs.skip_build != 'true' && github.event_name == 'push' && startsWith(github.ref, 'refs/heads/pr-crew/merge-train/')
        shell: bash"
assert_contains "$block" "- name: Verify post-clean initialization (destructive)
        if: github.event_name == 'push' && github.ref == 'refs/heads/main' && (steps.changed-files.outputs.skip_build != 'true' || steps.changed-files.outputs.verified_run != '')
        shell: pwsh
        run: pwsh -NoProfile -File scripts/ci-post-clean-destructive.ps1"
count_lines_containing "$block" 'git clean'
assert_equal 0 "$line_count"
workflow_job docs
block="$workflow_block"
assert_contains "$block" 'bash scripts/test-agent-instructions.sh'
count_lines_containing "$block" 'skip_build'
assert_equal 0 "$line_count"
read_file "$root/.gitea/workflows/aislop.yml"
count_lines_containing "$file_text" 'skip_build'
assert_equal 1 "$line_count"
read_file "$root/.gitea/workflows/test.yml"
count_lines_matching "$file_text" '^[[:space:]]+paths(-ignore)?:'
assert_equal 0 "$line_count"
# Sets job_condition_text to job $1's job-level condition, joining a folded (>-) condition into one line.
job_condition() {
    local line multi=false joined=''
    job_condition_text=''
    workflow_job "$1"
    while IFS= read -r line; do
        if [[ "$line" == '    if: >-' ]]; then
            multi=true
            continue
        fi
        if [[ "$multi" == true && "$line" == '      '* ]]; then
            line="${line#      }"
            if [[ -z "$joined" ]]; then joined="$line"; else joined+=" $line"; fi
            continue
        fi
        if [[ "$multi" == true ]]; then
            job_condition_text="$joined"
            return
        fi
        if [[ "$line" == '    if: '* ]]; then
            job_condition_text="${line#    if: }"
            return
        fi
        if [[ "$line" =~ ^\ \ \ \ [a-z] && ! "$line" =~ ^\ \ \ \ (needs|if): ]]; then return; fi
    done <<< "$workflow_block"
}
# Pull requests and pushes (main and merge train) run the uninstrumented jobs; the coverage jobs run only on the
# enabled nightly schedule or a manual dispatch.
job_condition windows
assert_equal "vars.WINDOWS_CI != 'off' && (github.event_name == 'pull_request' || github.event_name == 'push')" "$job_condition_text"
job_condition linux
assert_equal "github.event_name == 'pull_request' || github.event_name == 'push'" "$job_condition_text"
job_condition windows-coverage
assert_equal "vars.WINDOWS_CI != 'off' && ((github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch')" "$job_condition_text"
job_condition windows-debug
assert_equal "vars.WINDOWS_CI != 'off' && ((github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch')" "$job_condition_text"
job_condition linux-coverage
assert_equal "(github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch'" "$job_condition_text"
for job in docs linux-package; do
    job_condition "$job"
    assert_equal "(github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off')" "$job_condition_text"
done
job_condition report-guard
assert_equal "github.event_name == 'pull_request'" "$job_condition_text"
job_condition added-lines
assert_equal "always() && github.event_name == 'pull_request' && needs.windows.result != 'skipped'" "$job_condition_text"
workflow_job added-lines
assert_contains "$workflow_block" 'needs: [windows]'
assert_contains "$workflow_block" 'runs-on: ubuntu-latest'
job_condition publish-report
assert_equal "always() && !cancelled() && needs.linux-coverage.result == 'success' && (needs.windows-coverage.result == 'success' || needs.windows-coverage.result == 'skipped') && github.ref == 'refs/heads/main' && ((github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch')" "$job_condition_text"
# The coverage floor is the only job that fails on a threshold, and only the nightly (or a manual dispatch) runs it.
job_condition coverage-floor
assert_equal "always() && !cancelled() && needs.linux-coverage.result == 'success' && (needs.windows-coverage.result == 'success' || needs.windows-coverage.result == 'skipped') && ((github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off') || github.event_name == 'workflow_dispatch')" "$job_condition_text"
workflow_job coverage-floor
assert_contains "$workflow_block" 'needs: [windows-coverage, linux-coverage]'
assert_contains "$workflow_block" 'skipped) windows_arguments=(--windows-skipped)'
assert_contains "$workflow_block" 'python3 -B tools/coverage_floor.py --floors tools/nightly-coverage-floors.json'
assert_contains "$workflow_block" 'failures: ${{ steps.floor.outputs.failures }}'
job_condition nightly-alert
assert_equal "always() && github.event_name == 'schedule' && vars.NIGHTLY_CI != 'off' && github.ref == 'refs/heads/main'" "$job_condition_text"
workflow_job nightly-alert
assert_contains "$workflow_block" 'needs: [windows-coverage, windows-debug, linux-coverage, coverage-floor, docs, linux-package, publish-report]'
assert_contains "$workflow_block" 'windows-debug=${{ needs.windows-debug.result }}'
assert_contains "$workflow_block" 'coverage-floor=${{ needs.coverage-floor.result }}'
assert_contains "$workflow_block" 'FLOOR_FAILURES: ${{ needs.coverage-floor.outputs.failures }}'
assert_contains "$workflow_block" 'run: python3 -B tools/nightly_alert_issue.py'
assert_contains "$workflow_block" "GITEA_TOKEN: \${{ secrets.CI_REPORT_TOKEN }}"
workflow_job publish-report
block="$workflow_block"
assert_contains "$block" 'runs-on: ubuntu-latest'
assert_contains "$block" 'needs: [windows-coverage, linux-coverage]'
assert_contains "$block" "- name: Download the Windows coverage artifact
        if: needs.windows-coverage.result == 'success'"
assert_contains "$block" 'run: bash scripts/publish-test-report-summary.sh'
workflow_job linux
assert_contains "$workflow_block" 'run: python3 -B tools/test_generate_test_report.py'
root="$scratch/negative"
write_negative_workflow drop-event-filter
job_condition windows
assert_equal "vars.WINDOWS_CI != 'off'" "$job_condition_text"
for job in linux docs linux-package; do
    write_negative_workflow job-true "$job"
    job_condition "$job"
    assert_equal 'true' "$job_condition_text"
    write_negative_workflow job-nightly "$job"
    job_condition "$job"
    assert_equal "vars.NIGHTLY_CI != 'off'" "$job_condition_text"
    write_negative_workflow job-delete "$job"
    job_condition "$job"
    assert_equal '' "$job_condition_text"
done
root="$real_root"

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

printf 'ci-preflight.tests.sh: %s checks, %s failures\n' "$checks" "$failures"
[[ "$failures" -eq 0 ]]
