#!/usr/bin/env bash
# shellcheck disable=SC1091,SC2034,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Local --changed-from gate selection by path scope.
# Sourced by scripts/ci-preflight.tests.sh.

# Local --changed-from applies the same path scopes as CI.
check_gate_selection() {
    local paths="$1" gate
    shift
    changed_paths="$paths"
    inspection_status=0
    run_case --changed-from main
    assert_equal 0 "$status"
    assert_contains "$output" $'PASS core\n'
    assert_contains "$output" 'PASS windows'
    assert_contains "$output" 'PASS docs'
    assert_contains "$output" 'PASS aislop'
    for gate in preflight-tests post-clean-tests core-tools build-script aislop-tests coverage-child coverage-status generate-test-report release-offline init-pester sync; do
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
check_gate_selection 'tools/trx_outcomes.py' core-tools
check_gate_selection 'scripts/ci-post-clean-destructive.tests.sh' preflight-tests post-clean-tests coverage-child
check_gate_selection 'tools/ci-preflight.sh' preflight-tests post-clean-tests core-tools build-script aislop-tests coverage-child coverage-status generate-test-report release-offline init-pester sync
check_gate_selection 'unknown.txt' preflight-tests post-clean-tests core-tools build-script aislop-tests coverage-child coverage-status generate-test-report release-offline init-pester sync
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
assert_contains "$output" 'SKIP core: workflow docs-only/pin-only filter'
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
assert_contains "$output" $'PASS core\n'
assert_contains "$output" 'SKIP windows: requires windows (host linux)'
assert_contains "$output" 'SKIP post-clean-tests: requires windows (host linux)'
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
