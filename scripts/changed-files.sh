#!/usr/bin/env bash
# One conservative repository-relative path rule for CI and local preflight.
# shellcheck disable=SC2030,SC2031 # the classifiers are subshell functions on purpose: LC_ALL and nocasematch never reach the sourcing caller

# Tooling self-test scopes, in output order; docs/quality-gates.md records how each input set was derived.
changed_files_all_path_scopes=(
    preflight-tests build-script aislop-tests coverage-child coverage-status
    generate-test-report release-offline init sync linux-package-tests init-pester benchmark-report native-build-cache
    nightly-alert added-lines verified-tree core-tools linux-package-build
)

# Pairs of a case-sensitive glob ("*" also matches "/") and the scope it selects. A path collects every
# matching rule's scope; "all" selects every scope and "none" marks a known path that selects no scope.
# A path that matches no rule selects every scope.
changed_files_path_scope_rules=(
    '.gitea/workflows/*' all
    'scripts/changed-files.sh' all
    'scripts/ci-changed-files.sh' all
    'scripts/ci-preflight.tests.sh' all
    'scripts/ci-preflight.tests.*.sh' all
    'tools/ci-preflight.sh' all
    'scripts/ci-post-clean-destructive.ps1' preflight-tests
    'scripts/ci-post-clean-destructive.tests.sh' preflight-tests
    'tools/check_workflow.py' preflight-tests
    'tools/workflow_steps.py' preflight-tests
    'tools/workflow_core.py' preflight-tests
    'tools/test_check_workflow.py' preflight-tests
    'scripts/build-windows.ps1' build-script
    'scripts/build-windows.tests.ps1' build-script
    'scripts/build-windows.companion.tests.ps1' build-script
    'scripts/build-windows.native-coverage.tests.ps1' build-script
    'scripts/build-windows.release-caller.tests.ps1' build-script
    'scripts/build-windows.project-contract.tests.ps1' build-script
    'scripts/build-windows.native-items.tests.ps1' build-script
    'scripts/build-windows.assertion-helpers.tests.ps1' build-script
    'scripts/windows-tools.ps1' build-script
    'scripts/test-assertions.ps1' build-script
    'scripts/coverage-child.ps1' build-script
    'scripts/coverage-log.ps1' build-script
    'scripts/native-coverage.ps1' build-script
    'scripts/run-coverage.ps1' build-script
    'scripts/run-tests.ps1' build-script
    'scripts/test-query-instrumentation.ps1' build-script
    'tools/query_instrumentation_trx.py' build-script
    'tools/test_query_instrumentation_trx.py' build-script
    'scripts/release.ps1' build-script
    'scripts/Test-ReleasePackages.ps1' build-script
    'init.ps1' build-script
    'init.sh' build-script
    'MFTLib.sln' build-script
    'Directory.Build.props' build-script
    'Directory.Build.targets' build-script
    'MFTLibNative.Linux.props' build-script
    'native-coverage.runsettings' build-script
    '*.csproj' build-script
    '*.vcxproj' build-script
    'scripts/ci-aislop.ps1' aislop-tests
    'scripts/ci-aislop.tests.ps1' aislop-tests
    'scripts/test-assertions.ps1' aislop-tests
    '.gitignore' aislop-tests
    'scripts/coverage-status.ps1' coverage-status
    'scripts/test-coverage-status.ps1' coverage-status
    'scripts/test-assertions.ps1' coverage-status
    'scripts/run-coverage.ps1' coverage-status
    'scripts/run-tests.ps1' coverage-status
    'scripts/coverage-linux.sh' coverage-status
    'MFTLib.Tests/MFTLib.Tests.csproj' coverage-status
    'tools/generate_test_report.py' generate-test-report
    'tools/test_generate_test_report.py' generate-test-report
    'tools/coverage_decrease.py' generate-test-report
    'tools/test_coverage_decrease.py' generate-test-report
    'tools/coverage_floor.py' generate-test-report
    'tools/test_coverage_floor.py' generate-test-report
    'tools/combine_coverage.py' generate-test-report
    'tools/native_line_coverage.py' generate-test-report
    'tools/test_combine_coverage.py' generate-test-report
    'tools/nightly-coverage-floors.json' generate-test-report
    'scripts/test-release-offline.sh' release-offline
    'scripts/test-release-package-validation.ps1' release-offline
    'scripts/test-release-package-validation.fixtures.ps1' release-offline
    'scripts/test-release-package-validation.native-integration.ps1' release-offline
    'scripts/test-release-package-validation.assembly-metadata.ps1' release-offline
    'scripts/test-release-package-validation.native-inspection.ps1' release-offline
    'scripts/test-release-package-validation.package-entries.ps1' release-offline
    'scripts/test-release-notes.ps1' release-offline
    'scripts/Test-ReleasePackages.ps1' release-offline
    'scripts/QueryInstrumentationMetadata.cs' release-offline
    'scripts/WindowsNativeInstructions.ps1' release-offline
    'scripts/windows-tools.ps1' release-offline
    'scripts/release.ps1' release-offline
    'CHANGELOG.md' release-offline
    'init.ps1' init
    'init.sh' init
    'init.bat' init
    'scripts/build-windows.ps1' init
    'scripts/windows-tools.ps1' init
    'scripts/build-linux.sh' init
    'scripts/init.tests.sh' init
    'scripts/sync_consumers.sh' sync
    'scripts/sync_consumers.tests.sh' sync
    'scripts/sync_consumers_*.sh' sync
    'scripts/sync_consumers.tests.*.sh' sync
    'scripts/mftlib_submodules.sh' sync
    'scripts/expected_consumers.sh' sync
    'scripts/expected_consumers.txt' sync
    'scripts/auto_bump_pull_request.sh' sync
    'scripts/consumer_inputs.sh' sync
    'scripts/consumer_inputs.txt' sync
    'scripts/check-linux-native.sh' linux-package-tests
    'scripts/check-linux-native.tests.sh' linux-package-tests
    'init.ps1' init-pester
    'init.bat' init-pester
    'scripts/init.tests.ps1' init-pester
    'scripts/test-init-pester.ps1' init-pester
    'scripts/windows-tools.ps1' init-pester
    'scripts/benchmark-quiet-gate.ps1' benchmark-report
    'scripts/benchmark-report-capture.ps1' benchmark-report
    'scripts/benchmark-report-issue.ps1' benchmark-report
    'scripts/benchmark-report-refresh.ps1' benchmark-report
    'scripts/benchmark-report.tests.ps1' benchmark-report
    'scripts/test-assertions.ps1' benchmark-report
    'scripts/benchmark-report-workflow.tests.sh' benchmark-report
    'scripts/publish-test-report-summary.sh' benchmark-report
    'tools/nightly_alert_issue.py' nightly-alert
    'tools/test_nightly_alert_issue.py' nightly-alert
    'scripts/added-lines-report.sh' added-lines
    'scripts/added-lines-report.tests.sh' added-lines
    'scripts/native-build-cache.tests.sh' native-build-cache
    'scripts/native-build-cache-key.sh' native-build-cache
    'scripts/build-linux.sh' native-build-cache
    'scripts/build-windows.ps1' native-build-cache
    'scripts/coverage-linux.sh' native-build-cache
    'scripts/windows-tools.ps1' native-build-cache
    'Directory.Build.props' native-build-cache
    'Directory.Build.targets' native-build-cache
    'MFTLibNative.Linux.props' native-build-cache
    'MFTLibNative/*' native-build-cache
    'tools/verified_tree.py' verified-tree
    'tools/test_verified_tree.py' verified-tree
    'scripts/run-tests-core.sh' core-tools
    'scripts/run-tests-core.tests.sh' core-tools
    'scripts/run-tests-linux.sh' core-tools
    'scripts/run-tests-macos.sh' core-tools
    'scripts/build-linux.sh' core-tools
    'tools/trx_outcomes.py' core-tools
    'tools/test_trx_outcomes.py' core-tools
    'tools/core-skipped-tests.txt' core-tools
    'tools/post_advisory_coverage.py' core-tools
    'tools/test_post_advisory_coverage.py' core-tools
    'MFTLib/*' linux-package-build
    'MFTLib.Tests/*' linux-package-build
    'MFTLibTestExtensions/*' linux-package-build
    'SampleProgram.Direct/*' linux-package-build
    'SampleProgram.Shared/*' linux-package-build
    'SampleProgram.Watch/*' linux-package-build
    'Benchmark/*' linux-package-build
    'VolumeAccuracy/*' linux-package-build
    'ExternalAnnotations/*' linux-package-build
    'MFTLibNative/*' linux-package-build
    'NativeParseDemo/*' linux-package-build
    'scripts/package-smoke/Directory.Build.props' linux-package-build
    'scripts/package-smoke/Program.cs' linux-package-build
    'scripts/package-smoke/packages.lock.json' linux-package-build
    '*.csproj' linux-package-build
    'Directory.Build.props' linux-package-build
    'Directory.Build.targets' linux-package-build
    'MFTLibNative.Linux.props' linux-package-build
    'scripts/build-linux.sh' linux-package-build
    'scripts/check-linux-native.sh' linux-package-build
    'scripts/smoke-package-linux.sh' linux-package-build
    'scripts/native-build-cache-key.sh' linux-package-build
    'scripts/QueryInstrumentationMetadata.cs' linux-package-build
    'LICENSE.txt' linux-package-build
    'README.md' linux-package-build
    'MFTLib/*' none
    'MFTLib.Tests/*' none
    'MFTLibTestExtensions/*' none
    'SampleProgram.Direct/*' none
    'SampleProgram.Shared/*' none
    'SampleProgram.Watch/*' none
    'Benchmark/*' none
    'VolumeAccuracy/*' none
    'ExternalAnnotations/*' none
    'scripts/package-smoke/Directory.Build.props' none
    'scripts/package-smoke/Program.cs' none
    'scripts/package-smoke/packages.lock.json' none
    'MFTLib.sln.DotSettings' none
    'LICENSE.txt' none
    '.plan' none
    '.maintenance.json' none
)

changed_files_path_is_unsafe() {
    case "$1" in
        *\\*|/*|./*|../*|*/./*|*/../*|*//*|*/|*[[:cntrl:]]*) return 0 ;;
    esac
    return 1
}

changed_files_path_is_docs() {
    [[ "$1" =~ ^(\.aislop/fork-commit|docs/.+|[^/]+\.md)$ ]]
}

changed_files_skip_build() (
    export LC_ALL=C
    shopt -u nocasematch
    local path observed=false has_pin=false has_other=false
    while IFS= read -r path || [[ -n "$path" ]]; do
        path="${path%$'\r'}"
        [[ -z "$path" ]] && continue
        observed=true
        if changed_files_path_is_unsafe "$path" || ! changed_files_path_is_docs "$path"; then
            printf 'false\n'
            return 0
        fi
        if [[ "$path" == .aislop/fork-commit ]]; then
            has_pin=true
        else
            has_other=true
        fi
        if [[ "$has_pin" == true && "$has_other" == true ]]; then
            printf 'false\n'
            return 0
        fi
    done
    printf '%s\n' "$observed"
)

# Prints true only when at least one path changed and every path is exactly the aislop pin file.
changed_files_pin_only() (
    export LC_ALL=C
    shopt -u nocasematch
    local path observed=false
    while IFS= read -r path || [[ -n "$path" ]]; do
        path="${path%$'\r'}"
        [[ -z "$path" ]] && continue
        observed=true
        if [[ "$path" != .aislop/fork-commit ]]; then
            printf 'false\n'
            return 0
        fi
    done
    printf '%s\n' "$observed"
)

# Prints the selected tooling self-test scopes, one per line in changed_files_all_path_scopes order.
changed_files_path_scopes() (
    export LC_ALL=C
    shopt -u nocasematch
    local path pattern scope index known has_pin=false has_other=false
    # A space-delimited set: macOS ships bash 3.2, which has no associative arrays.
    local selected=' '
    while IFS= read -r path || [[ -n "$path" ]]; do
        path="${path%$'\r'}"
        [[ -z "$path" ]] && continue
        if [[ "$path" == .aislop/fork-commit ]]; then
            has_pin=true
            continue
        fi
        has_other=true
        if changed_files_path_is_unsafe "$path"; then
            selected+='all '
            break
        fi
        known=false
        if changed_files_path_is_docs "$path"; then known=true; fi
        # The Windows coverage-child enumeration matches script extensions case-insensitively.
        case "$path" in
            scripts/*.[pP][sS]1|scripts/*.[pP][sS][mM]1|scripts/*.[sS][hH]|scripts/*.[bB][aA][tT]|scripts/*.[cC][mM][dD])
                known=true
                selected+='coverage-child ' ;;
        esac
        for ((index = 0; index < ${#changed_files_path_scope_rules[@]}; index += 2)); do
            pattern="${changed_files_path_scope_rules[index]}"
            # shellcheck disable=SC2053 # the unquoted right-hand side is deliberately a glob
            if [[ "$path" == $pattern ]]; then
                known=true
                selected+="${changed_files_path_scope_rules[index + 1]} "
            fi
        done
        if [[ "$known" == false ]]; then
            selected+='all '
            break
        fi
    done
    # Empty input and mixed pin diffs both require a full run.
    if [[ "$has_pin" == "$has_other" ]]; then selected+='all '; fi
    for scope in "${changed_files_all_path_scopes[@]}"; do
        if [[ "$selected" == *" all "* || "$selected" == *" $scope "* ]]; then
            printf '%s\n' "$scope"
        fi
    done
)

changed_files_main() {
    case "$#:${1:-}" in
        0:) changed_files_skip_build ;;
        1:--path-scopes) changed_files_path_scopes ;;
        1:--pin-only) changed_files_pin_only ;;
        *) printf 'usage: changed-files.sh [--path-scopes|--pin-only]\n' >&2; return 2 ;;
    esac
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    changed_files_main "$@"
fi
