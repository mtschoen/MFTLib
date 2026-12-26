#!/usr/bin/env bash
# shellcheck disable=SC1091,SC2034,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Structural workflow checks.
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
