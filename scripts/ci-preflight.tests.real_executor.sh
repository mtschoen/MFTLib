#!/usr/bin/env bash
# shellcheck disable=SC1091,SC2034,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# The real executor with the external launchers doubled.
# Sourced by scripts/ci-preflight.tests.sh.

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
        assert_contains "$output" 'INVOKED pwsh -NoProfile -File scripts/run-tests.ps1 -Selection OsSpecific -NoCoverage'
    else
        assert_contains "$output" 'INVOKED bash scripts/run-tests-linux.sh --selection os-specific
INVOKED bash scripts/coverage-linux.sh --query-instrumentation-only --release-native'
    fi
    assert_contains "$output" 'SKIP nightly-coverage: runs only when named'
    count_lines_containing "$output" 'scripts/run-coverage.ps1'
    assert_equal 0 "$line_count"
    count_lines_containing "${output//scripts\/coverage-linux.sh --query-instrumentation-only --release-native/}" 'scripts/coverage-linux.sh'
    assert_equal 0 "$line_count"
done
# The core gate runs on every host, then rejects skipped tests, but only after the tests passed.
for scenario in success test-failure skipped-test; do
    use_real_executor
    preflight_platform() { printf 'linux'; }
    bash() {
        if [[ "$*" == *--describe-host ]]; then printf 'system=Linux\nresults_directory=TestResults/linux\n'; return 0; fi
        printf 'INVOKED bash %s\n' "$*"
        [[ "$scenario" != test-failure || "$*" != *run-tests-core.sh\ --coverage ]]
    }
    python3() {
        printf 'INVOKED python3 %s\n' "$*"
        [[ "$scenario" != skipped-test || "$*" != *trx_outcomes.py\ skipped* ]]
    }
    preflight_main --only core > "$capture"
    status=$?
    restore_harness_doubles
    read_capture output "$capture"
    assert_contains "$output" 'INVOKED bash scripts/run-tests-core.tests.sh
INVOKED python3 -B tools/test_trx_outcomes.py
INVOKED python3 -B tools/test_post_advisory_coverage.py'
    assert_contains "$output" 'INVOKED bash scripts/run-tests-core.sh --coverage'
    count_exact_lines "$output" 'INVOKED python3 -B tools/trx_outcomes.py skipped TestResults/linux/tests.trx tools/core-skipped-tests.txt'
    if [[ "$scenario" == test-failure ]]; then assert_equal 0 "$line_count"; else assert_equal 1 "$line_count"; fi
    if [[ "$scenario" == success ]]; then
        assert_equal 0 "$status"
        assert_contains "$output" $'PASS core\n'
    else
        assert_equal 1 "$status"
        assert_contains "$output" 'FAIL core: exit 1'
    fi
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
