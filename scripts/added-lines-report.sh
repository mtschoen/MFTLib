#!/usr/bin/env bash
# added-lines-report.sh - advisory added-lines coverage for a pull request (.gitea/workflows/test.yml, job added-lines):
# the executable lines the pull request adds or changes that the core job's coverlet Cobertura file shows
# uncovered, from diff-cover (12.0.0, provisioned in the Linux runner image, never installed by a workflow step).
# The markdown goes to the job summary. The script never fails the run: a missing tool, report or base is stated in
# the summary instead of skipping silently.
#
# Usage: added-lines-report.sh COBERTURA_FILE BASE_REFERENCE SUMMARY_FILE
# MEASURED_SYSTEM names the operating system the core job ran on; code for another system is uncovered there.
# ADDED_LINES_TOOL overrides the tool name (the tests substitute a fake).
set -u

added_lines_heading="### Added-lines coverage, pull request selection${MEASURED_SYSTEM:+, measured on $MEASURED_SYSTEM} (advisory)"

# Prints the merge base of the pull request base reference and HEAD, or nothing when it cannot be found.
added_lines_base_commit() {
    local base="$1" unshallow=()
    [[ -n "$base" && "$base" != -* ]] || return 1
    if [[ "$(git rev-parse --is-shallow-repository)" == true ]]; then unshallow=(--unshallow); fi
    git fetch --no-tags ${unshallow[@]+"${unshallow[@]}"} origin "$base" >&2 || return 1
    git merge-base FETCH_HEAD HEAD
}

# Rewrites the filenames in a Cobertura XML file, which coverlet records relative to a drive or directory of the machine
# that measured, to repository-relative slash paths so diff-cover matches them to the Git diff. The sources then name
# this checkout. Returns 0 when output was written, 1 to use the original file.
added_lines_normalize_cobertura() {
    local cobertura="$1" output="$2" repo_root
    repo_root="$(git rev-parse --show-toplevel 2>/dev/null || pwd)"
    "${PYTHON_COMMAND:-python3}" - "$cobertura" "$output" "$repo_root" <<'PY' 2>/dev/null
import os
import sys
import xml.etree.ElementTree as ET

src_path, dst_path, repo_root = sys.argv[1], sys.argv[2], sys.argv[3]
try:
    tree = ET.parse(src_path)
except ET.ParseError:
    sys.exit(1)

root = tree.getroot()
classes = list(root.iter("class"))
prefix = None
resolved = {}

for cls in classes:
    raw = cls.get("filename")
    if not raw:
        continue
    parts = [p for p in raw.replace("\\", "/").split("/") if p]
    for i in range(len(parts)):
        candidate = "/".join(parts[i:])
        if os.path.isfile(os.path.join(repo_root, candidate)):
            resolved[id(cls)] = candidate
            if prefix is None and i > 0:
                prefix = "/".join(parts[:i]) + "/"
            break

for cls in classes:
    raw = cls.get("filename")
    if not raw:
        continue
    if id(cls) in resolved:
        cls.set("filename", resolved[id(cls)])
    else:
        normalized = raw.replace("\\", "/")
        if prefix and normalized.startswith(prefix):
            normalized = normalized[len(prefix):]
        cls.set("filename", normalized)

for source in root.iter("source"):
    source.text = "."

tree.write(dst_path, encoding="utf-8", xml_declaration=True)
PY
}

# Prints the summary markdown for one run; always returns 0.
added_lines_report() {
    local cobertura="$1" base_commit="$2" tool="${ADDED_LINES_TOOL:-diff-cover}" work markdown markdown_target normalized input_xml output
    if [[ -z "$base_commit" ]]; then
        printf '%s\n\nNot produced: no pull request base to compare with.\n' "$added_lines_heading"
        return 0
    fi
    if [[ ! -f "$cobertura" ]]; then
        printf '%s\n\nNot produced: no Cobertura report at %s (the core job did not upload one).\n' "$added_lines_heading" "$cobertura"
        return 0
    fi
    if ! command -v "$tool" > /dev/null 2>&1; then
        printf '%s\n\nNot produced: %s is not installed on this runner (prerequisite: diff-cover 12.0.0 in the Linux runner image).\n' "$added_lines_heading" "$tool"
        return 0
    fi
    work="$(mktemp -d)"
    markdown="$work/report.md"
    markdown_target="$markdown"
    if [[ "${OSTYPE:-}" == msys* ]]; then
        markdown_target="$(cygpath -m "$markdown" 2>/dev/null)" || markdown_target="$markdown"
        [[ -n "$markdown_target" ]] || markdown_target="$markdown"
    fi
    normalized="$work/coverage.xml"
    input_xml="$cobertura"
    if added_lines_normalize_cobertura "$cobertura" "$normalized"; then
        input_xml="$normalized"
    fi
    if output="$("$tool" "$input_xml" --compare-branch "$base_commit" --show-uncovered --format "markdown:$markdown_target" 2>&1)"; then
        printf '%s\n\n%s\n\nAdvisory only: it never fails a run.\n' "$added_lines_heading" "$(cat "$markdown")"
    else
        printf '%s\n\nNot produced: %s failed: %s\n' "$added_lines_heading" "$tool" "$(head -n 3 <<< "$output" | tr '\n' ' ')"
    fi
    rm -rf "$work"
    return 0
}

added_lines_main() {
    local base_commit report
    base_commit="$(added_lines_base_commit "${2:-}")" || base_commit=''
    report="$(added_lines_report "${1:-}" "$base_commit")"
    printf '%s\n' "$report"
    if [[ -n "${3:-}" ]]; then printf '%s\n' "$report" >> "$3"; fi
    return 0
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    added_lines_main "$@"
fi
