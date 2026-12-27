#!/usr/bin/env bash
# shellcheck disable=SC1091,SC2034,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Dispatcher argument handling, gate outcomes and selection-only runs.
# Sourced by scripts/ci-preflight.tests.sh.

for arguments in '' '--unknown' '--only' '--changed-from' '--only missing' '--all --only docs' '--all --all'; do
    # Intentional splitting models these literal CLI argument vectors.
    read -r -a vector <<< "$arguments"
    run_case ${vector[@]+"${vector[@]}"}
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
