#!/usr/bin/env bash
# Platform contract: Windows (Git Bash) and Linux; unavailable gates are SKIP.
set -uo pipefail
preflight_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)" || exit 2

preflight_platform() {
    case "$(uname -s)" in
        MINGW*|MSYS*|CYGWIN*) printf 'windows' ;;
        Linux*) printf 'linux' ;;
        *) printf 'unsupported' ;;
    esac
}

preflight_changed_paths() {
    # Local adapter: compares the supplied ref directly with the working tree. CI's adapter (scripts/ci-changed-files.sh) diffs FETCH_HEAD...HEAD.
    git diff --no-renames --name-only "$1" -- &&
        git ls-files --others --exclude-standard
}

preflight_execute() {
    case "$1" in
        script-syntax) pwsh -NoProfile -File scripts/test-script-syntax.ps1 ;;
        script-syntax-tests) pwsh -NoProfile -File scripts/script-syntax.tests.ps1 ;;
        docs) bash scripts/test-agent-instructions.sh ;;
        preflight-tests) bash scripts/ci-preflight.tests.sh ;;
        post-clean-tests) bash scripts/ci-post-clean-destructive.tests.sh ;;
        build-script) pwsh -NoProfile -File scripts/build-windows.tests.ps1 ;;
        coverage-child) pwsh -NoProfile -File scripts/test-native-coverage-elevated.ps1 ;;
        aislop-tests) pwsh -NoProfile -File scripts/ci-aislop.tests.ps1 ;;
        coverage-status) pwsh -NoProfile -File scripts/test-coverage-status.ps1 ;;
        generate-test-report) python3 -B tools/test_generate_test_report.py && python3 -B tools/test_coverage_decrease.py &&
            python3 -B tools/test_coverage_floor.py &&
            python3 -B tools/test_combine_coverage.py ;;
        release-offline) bash scripts/test-release-offline.sh ;;
        core-tools) bash scripts/run-tests-core.tests.sh &&
            python3 -B tools/test_trx_outcomes.py &&
            python3 -B tools/test_post_advisory_coverage.py ;;
        core)
            local results_directory
            results_directory="$(bash scripts/run-tests-core.sh --describe-host | sed -n 's/^results_directory=//p')"
            bash scripts/run-tests-core.sh --coverage &&
                python3 -B tools/trx_outcomes.py skipped "$results_directory/tests.trx" tools/core-skipped-tests.txt
            ;;
        windows)
            pwsh -NoProfile -File scripts/run-tests.ps1 -Selection OsSpecific -NoCoverage &&
                pwsh -NoProfile -File scripts/test-query-instrumentation.ps1
            ;;
        windows-coverage) pwsh -NoProfile -File scripts/run-coverage.ps1 -NonInteractive ;;
        init-pester) pwsh -NoProfile -File scripts/test-init-pester.ps1 ;;
        windows-package-smoke) pwsh -NoProfile -File scripts/smoke-package-windows.ps1 ;;
        linux)
            bash scripts/run-tests-linux.sh --selection os-specific &&
                bash scripts/coverage-linux.sh --query-instrumentation-only --release-native
            ;;
        linux-coverage)
            bash scripts/coverage-linux.sh &&
                bash scripts/coverage-linux.sh --query-instrumentation-only
            ;;
        nightly-alert) python3 -B tools/test_nightly_alert_issue.py ;;
        added-lines) bash scripts/added-lines-report.tests.sh ;;
        verified-tree) python3 -B tools/test_verified_tree.py ;;
        sync) bash scripts/sync_consumers.tests.sh ;;
        linux-package-tests) bash scripts/check-linux-native.tests.sh ;;
        linux-package-build) bash scripts/build-linux.sh ;;
        linux-package-check) bash scripts/check-linux-native.sh build/linux/libMFTLibNative.so ;;
        linux-package-smoke) bash scripts/smoke-package-linux.sh build/linux/libMFTLibNative.so ;;
        aislop)
            # The scanner requires the build's compiled assemblies for solution analysis.
            pwsh -NoProfile -File scripts/build-windows.ps1 &&
                pwsh -NoProfile -File scripts/ci-aislop.ps1
            ;;
        init-linux) bash scripts/init.tests.sh ;;
        *) printf 'Unknown gate: %s\n' "$1" >&2; return 2 ;;
    esac
}

preflight_gate() {
    # filtered: no (unfiltered), yes (docs-only/pin-only filter), or a path scope.
    # Package build gates apply both filters, matching the PR workflow.
    local scope="$1" gate="$2" required_platform="$3" filtered="$4"
    if [[ "$mode" == only && " ${scopes[*]} " != *" $scope "* ]]; then return; fi
    if [[ "$skip_build" == true && ( "$filtered" == yes || "$filtered" == linux-package-build ) ]]; then
        printf 'SKIP %s: workflow docs-only/pin-only filter\n' "$gate"
    elif [[ "$filtered" != no && "$filtered" != yes && "$path_scopes" != all &&
            " $path_scopes " != *" $filtered "* ]]; then
        printf 'SKIP %s: changed paths exercise none of its inputs\n' "$gate"
    elif [[ "$required_platform" != any && "$required_platform" != "$platform" ]]; then
        printf 'SKIP %s: requires %s (host %s)\n' "$gate" "$required_platform" "$platform"
        unavailable=$((unavailable + 1))
    else
        printf 'RUN %s\n' "$gate"
        # A subshell contains scripts' exits and working-directory/environment changes.
        if (preflight_execute "$gate"); then
            printf 'PASS %s\n' "$gate"
            passed=$((passed + 1))
        else
            local gate_status=$?
            printf 'FAIL %s: exit %s\n' "$gate" "$gate_status"
            failed=$((failed + 1))
        fi
    fi
}

preflight_main() {
    local mode='' base='' platform skip_build=false path_scopes=all changed classification selection skip_result
    local passed=0 failed=0 unavailable=0
    local -a scopes=()
    while [[ $# -gt 0 ]]; do
        case "$1" in
            --all)
                [[ -z "$mode" ]] || return 2
                mode=all; shift ;;
            --changed-from)
                [[ -z "$mode" && $# -ge 2 && "$2" != -* ]] || return 2
                mode=changed; base="$2"; shift 2 ;;
            --only)
                [[ ( -z "$mode" || "$mode" == only ) && $# -ge 2 ]] || return 2
                case "$2" in
                    docs|scripts|preflight-tests|build-script|coverage-status|generate-test-report|release-offline|core|windows|linux|sync|linux-package|aislop|init|nightly-alert|added-lines|windows-coverage|linux-coverage) ;;
                    *) printf 'Unknown scope: %s\n' "$2" >&2; return 2 ;;
                esac
                mode=only; scopes+=("$2"); shift 2 ;;
            *) printf 'Unknown argument: %s\n' "$1" >&2; return 2 ;;
        esac
    done
    if [[ -z "$mode" ]]; then
        printf 'usage: bash tools/ci-preflight.sh (--all | --changed-from <ref> | --only <scope>)\n' >&2
        return 2
    fi
    platform="$(preflight_platform)"
    printf 'Preflight; host %s; selection %s\n' "$platform" "$mode"
    if [[ "$mode" == changed ]]; then
        if changed="$(preflight_changed_paths "$base")"; then
            # A subshell contains a classifier that exits; only a complete result narrows the run.
            if classification="$(
                source "$preflight_root/scripts/changed-files.sh" &&
                    skip_result="$(changed_files_skip_build <<< "$changed")" &&
                    printf '%s\n' "$skip_result" &&
                    changed_files_path_scopes <<< "$changed" &&
                    printf 'complete\n'
            )" && [[ "${classification##*$'\n'}" == complete && "${classification%%$'\n'*}" =~ ^(true|false)$ ]]; then
                selection="${classification#*$'\n'}"
                selection="${selection%complete}"
                if [[ "${classification%%$'\n'*}" == true ]]; then
                    skip_build=true
                fi
                path_scopes="${selection//$'\n'/ }"
            else
                printf 'changed-file classification failed; running all gates\n'
            fi
        else
            printf 'changed-file inspection failed; running all gates\n'
        fi
    fi
    preflight_gate scripts script-syntax windows no
    preflight_gate scripts script-syntax-tests windows no
    preflight_gate preflight-tests preflight-tests any preflight-tests
    preflight_gate preflight-tests post-clean-tests windows preflight-tests
    preflight_gate docs docs any no
    preflight_gate build-script build-script windows build-script
    preflight_gate build-script aislop-tests windows aislop-tests
    preflight_gate build-script coverage-child windows coverage-child
    preflight_gate coverage-status coverage-status any coverage-status
    preflight_gate generate-test-report generate-test-report any generate-test-report
    preflight_gate release-offline release-offline any release-offline
    preflight_gate nightly-alert nightly-alert any nightly-alert
    preflight_gate added-lines added-lines any added-lines
    preflight_gate linux verified-tree any verified-tree
    preflight_gate core core-tools any core-tools
    if [[ "$mode" == only && " ${scopes[*]} " == *" windows "* && " ${scopes[*]} " != *" init "* ]]; then
        preflight_gate windows init-pester windows init-pester
    else
        preflight_gate init init-pester windows init-pester
    fi
    if [[ "$mode" == only && " ${scopes[*]} " == *" linux "* && " ${scopes[*]} " != *" init "* ]]; then
        preflight_gate linux init-linux linux init
    else
        preflight_gate init init-linux linux init
    fi
    preflight_gate core core any yes
    preflight_gate windows windows windows yes
    preflight_gate windows windows-package-smoke windows yes
    preflight_gate sync sync any sync
    preflight_gate linux linux linux yes
    preflight_gate linux-package linux-package-tests linux linux-package-tests
    preflight_gate linux-package linux-package-build linux linux-package-build
    preflight_gate linux-package linux-package-check linux linux-package-build
    preflight_gate linux-package linux-package-smoke linux linux-package-build
    preflight_gate aislop aislop windows no
    # The nightly coverage runs are not part of the pull request check; they run only when named with --only.
    if [[ "$mode" == only ]]; then
        preflight_gate windows-coverage windows-coverage windows no
        preflight_gate linux-coverage linux-coverage linux no
    fi
    if [[ "$mode" != only ]]; then
        printf 'SKIP coverage-publication: requires Gitea credentials and main-line status baseline (all hosts)\n'
        printf 'SKIP nightly-coverage: runs only when named (--only windows-coverage, --only linux-coverage)\n'
        printf 'SKIP post-clean-init: destructive push-to-main check in CI checkout (Windows only)\n'
        printf 'SKIP sync-publication: workflow runs hourly on main and on dispatch, writes consumer repositories (all hosts)\n'
        printf 'SKIP actions-infrastructure: runner provisioning, caches and artifact uploads (all hosts)\n'
    fi
    if [[ "$failed" -gt 0 ]]; then
        printf 'PREFLIGHT FAIL: %s passed, %s failed, %s unavailable host gates\n' "$passed" "$failed" "$unavailable"
        return 1
    fi
    printf 'PREFLIGHT PASS (selected host gates only): %s passed, %s unavailable host gates; CI verdict remains partial\n' "$passed" "$unavailable"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    cd "$preflight_root" || exit 2
    preflight_main "$@"
fi
