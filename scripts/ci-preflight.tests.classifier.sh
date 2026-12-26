#!/usr/bin/env bash
# shellcheck disable=SC1091,SC2034,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Docs-only and pin-only classification, and the path scope rules.
# Sourced by scripts/ci-preflight.tests.sh.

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
all_path_scopes='preflight-tests build-script aislop-tests coverage-child coverage-status generate-test-report release-offline init sync linux-package-tests init-pester benchmark-report native-build-cache nightly-alert added-lines verified-tree core-tools linux-package-build'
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
preflight-tests coverage-child|scripts/ci-post-clean-destructive.tests.sh
preflight-tests|tools/check_workflow.py
preflight-tests|tools/workflow_steps.py
preflight-tests|tools/workflow_core.py
preflight-tests|tools/test_check_workflow.py
build-script coverage-child|scripts/build-windows.tests.ps1
build-script coverage-child|scripts/build-windows.companion.tests.ps1
build-script coverage-child|scripts/build-windows.native-coverage.tests.ps1
build-script coverage-child|scripts/build-windows.release-caller.tests.ps1
build-script coverage-child|scripts/build-windows.project-contract.tests.ps1
build-script coverage-child|scripts/build-windows.native-items.tests.ps1
build-script coverage-child|scripts/build-windows.assertion-helpers.tests.ps1
build-script coverage-child|scripts/test-query-instrumentation.ps1
build-script coverage-child|scripts/coverage-log.ps1
build-script coverage-child init native-build-cache|scripts/build-windows.ps1
build-script coverage-child release-offline init init-pester native-build-cache|scripts/windows-tools.ps1
aislop-tests coverage-child|scripts/ci-aislop.ps1
build-script aislop-tests coverage-child coverage-status benchmark-report|scripts/test-assertions.ps1
aislop-tests|.gitignore
coverage-child|scripts/native-coverage-elevated.ps1
coverage-child|scripts/smoke-package-windows.ps1
coverage-child coverage-status|scripts/coverage-status.ps1
build-script coverage-child coverage-status|scripts/run-coverage.ps1
build-script coverage-child coverage-status|scripts/run-tests.ps1
coverage-child core-tools|scripts/run-tests-core.sh
coverage-child core-tools|scripts/run-tests-core.tests.sh
coverage-child core-tools|scripts/run-tests-linux.sh
coverage-child core-tools|scripts/run-tests-macos.sh
core-tools|tools/trx_outcomes.py
core-tools|tools/test_trx_outcomes.py
core-tools|tools/core-skipped-tests.txt
core-tools|tools/post_advisory_coverage.py
core-tools|tools/test_post_advisory_coverage.py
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
generate-test-report|tools/native_line_coverage.py
generate-test-report|tools/test_combine_coverage.py
generate-test-report|tools/nightly-coverage-floors.json
nightly-alert|tools/nightly_alert_issue.py
nightly-alert|tools/test_nightly_alert_issue.py
coverage-child release-offline|scripts/test-release-notes.ps1
coverage-child release-offline|scripts/test-release-package-validation.ps1
coverage-child release-offline|scripts/test-release-package-validation.fixtures.ps1
coverage-child release-offline|scripts/test-release-package-validation.native-integration.ps1
coverage-child release-offline|scripts/test-release-package-validation.assembly-metadata.ps1
coverage-child release-offline|scripts/test-release-package-validation.native-inspection.ps1
coverage-child release-offline|scripts/test-release-package-validation.package-entries.ps1
release-offline linux-package-build|scripts/QueryInstrumentationMetadata.cs
build-script coverage-child release-offline|scripts/release.ps1
release-offline|CHANGELOG.md
coverage-child init|scripts/init.tests.sh
init init-pester|init.bat
build-script init|init.sh
build-script init init-pester|init.ps1
coverage-child init native-build-cache core-tools linux-package-build|scripts/build-linux.sh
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
coverage-child sync|scripts/sync_consumers_bump.sh
coverage-child sync|scripts/sync_consumers.tests.unit.sh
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
all|scripts/ci-preflight.tests.classifier.sh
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
