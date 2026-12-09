#!/usr/bin/env bash
# Offline regression checks for scripts/added-lines-report.sh with a fake diff-cover.
set -u
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=scripts/added-lines-report.sh
source "$root/scripts/added-lines-report.sh"
checks=0
failures=0
assert_contains() {
    checks=$((checks + 1))
    if [[ "$1" != *"$2"* ]]; then failures=$((failures + 1)); printf 'FAIL: %s: expected to contain [%s], got [%s]\n' "$3" "$2" "$1"; fi
}

scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
: > "$scratch/coverage.cobertura.xml"
cat > "$scratch/fake-tool" <<'TOOL'
#!/usr/bin/env bash
printf '%s\n' "$*" > "$FAKE_TOOL_ARGUMENTS"
target=""
for argument in "$@"; do [[ "$argument" == markdown:* ]] && target="${argument#markdown:}"; done
if [[ "${FAKE_TOOL_FAILS:-}" == 1 ]]; then echo 'boom' >&2; exit 3; fi
printf 'Missing lines 10,12,15\n' > "$target"
TOOL
chmod +x "$scratch/fake-tool"
export FAKE_TOOL_ARGUMENTS="$scratch/arguments"

report="$(ADDED_LINES_TOOL="$scratch/fake-tool" added_lines_report "$scratch/coverage.cobertura.xml" abc123; echo "rc=$?")"
assert_contains "$report" 'Missing lines 10,12,15' 'the tool output is the report'
assert_contains "$report" 'Advisory only' 'the report says it is advisory'
assert_contains "$report" 'rc=0' 'success returns 0'
assert_contains "$(cat "$scratch/arguments")" "--compare-branch abc123 --show-uncovered --format markdown:" 'the verified command line'
assert_contains "$(cat "$scratch/arguments")" "$scratch/coverage.cobertura.xml" 'the Cobertura file is the first argument'

report="$(ADDED_LINES_TOOL="$scratch/fake-tool" added_lines_report "$scratch/coverage.cobertura.xml" ''; echo "rc=$?")"
assert_contains "$report" 'Not produced: no pull request base' 'no base is stated'
assert_contains "$report" 'rc=0' 'no base returns 0'

report="$(ADDED_LINES_TOOL="$scratch/fake-tool" added_lines_report "$scratch/missing.xml" abc123; echo "rc=$?")"
assert_contains "$report" 'Not produced: no Cobertura report' 'no report is stated'
assert_contains "$report" 'rc=0' 'no report returns 0'

report="$(ADDED_LINES_TOOL="$scratch/absent-tool" added_lines_report "$scratch/coverage.cobertura.xml" abc123; echo "rc=$?")"
assert_contains "$report" 'absent-tool is not installed on this runner' 'a missing tool is stated'
assert_contains "$report" 'rc=0' 'a missing tool returns 0'

report="$(FAKE_TOOL_FAILS=1 ADDED_LINES_TOOL="$scratch/fake-tool" added_lines_report "$scratch/coverage.cobertura.xml" abc123; echo "rc=$?")"
assert_contains "$report" 'failed: boom' 'a tool failure is stated'
assert_contains "$report" 'rc=0' 'a tool failure returns 0'

summary="$scratch/summary.md"
(cd "$scratch" && ADDED_LINES_TOOL="$scratch/fake-tool" added_lines_main "$scratch/coverage.cobertura.xml" '' "$summary" > /dev/null)
assert_contains "$(cat "$summary")" 'Not produced: no pull request base' 'the summary file receives the report'

cat > "$scratch/windows.cobertura.xml" <<'XML'
<?xml version="1.0" encoding="utf-8"?>
<coverage line-rate="0.5" branch-rate="1" version="1.9" timestamp="1796686913" lines-covered="1" lines-valid="2" branches-covered="0" branches-valid="0">
  <sources>
    <source>\</source>
  </sources>
  <packages>
    <package name="Benchmark" line-rate="0.5" branch-rate="1" complexity="1">
      <classes>
        <class name="Program" filename="C:\checkout\Benchmark\Program.cs" line-rate="0.5" branch-rate="1" complexity="1">
          <lines>
            <line number="5" hits="1" branch="False" />
            <line number="8" hits="0" branch="False" />
          </lines>
        </class>
      </classes>
    </package>
  </packages>
</coverage>
XML

cat > "$scratch/capture-xml-tool" <<'TOOL'
#!/usr/bin/env bash
cp "$1" "$CAPTURED_XML"
target=""
for argument in "$@"; do [[ "$argument" == markdown:* ]] && target="${argument#markdown:}"; done
printf 'ok\n' > "$target"
TOOL
chmod +x "$scratch/capture-xml-tool"
export CAPTURED_XML="$scratch/normalized.cobertura.xml"

(cd "$root" && ADDED_LINES_TOOL="$scratch/capture-xml-tool" added_lines_report "$scratch/windows.cobertura.xml" abc123 > /dev/null)
normalized_xml="$(cat "$CAPTURED_XML")"
assert_contains "$normalized_xml" '<source>.</source>' 'drive-rooted source element is normalized'
assert_contains "$normalized_xml" 'filename="Benchmark/Program.cs"' 'Windows drive-qualified filename is normalized to repo-relative slash path'
assert_contains "$normalized_xml" 'number="8" hits="0"' 'uncovered line is preserved in normalized Cobertura XML'
checks=$((checks + 1))
if [[ "$normalized_xml" == *"C:\\"* || "$normalized_xml" == *'hostexecutor'* ]]; then
    failures=$((failures + 1))
    printf 'FAIL: Windows prefix stripped: unexpected Windows path in [%s]\n' "$normalized_xml"
fi

if command -v diff-cover > /dev/null 2>&1; then
    repo="$scratch/repo"
    mkdir -p "$repo/Benchmark"
    printf 'line1\nline2\nline3\nline4\nold5\nline6\nline7\nold8\n' > "$repo/Benchmark/Program.cs"
    (
        cd "$repo" || exit 1
        git init -q
        git config user.email test@example.com
        git config user.name test
        git add Benchmark/Program.cs
        git commit -q -m base
        base_sha="$(git rev-parse HEAD)"
        printf 'line1\nline2\nline3\nline4\nnew5\nline6\nline7\nnew8\n' > "$repo/Benchmark/Program.cs"
        git add Benchmark/Program.cs
        git commit -q -m change
        real_report="$(added_lines_report "$scratch/windows.cobertura.xml" "$base_sha")"
        printf '%s' "$real_report" > "$scratch/real-report.md"
    )
    real_report="$(cat "$scratch/real-report.md")"
    checks=$((checks + 1))
    expected_row='^- Benchmark/Program&#46;cs \([0-9.]+%\): Missing lines 8$'
    if [[ "${OSTYPE:-}" == msys* ]]; then
        expected_row='^- (Benchmark/Program&#46;cs|benchmark/program&#46;cs) \([0-9.]+%\): Missing lines 8$'
    fi
    if ! grep -Eq "$expected_row" <<< "$real_report"; then
        failures=$((failures + 1))
        printf 'FAIL: real diff-cover should report only line 8 missing for Benchmark/Program.cs, got:\n%s\n' "$real_report"
    fi
fi

printf 'added-lines-report.tests.sh: %s checks, %s failures\n' "$checks" "$failures"
[[ "$failures" -eq 0 ]]
