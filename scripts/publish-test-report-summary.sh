#!/usr/bin/env bash
set -euo pipefail
# Git Bash on a Windows runner has no jq, and its Python is not named python3.
python_command=${PYTHON_COMMAND:-python3}
# Prints one string field of the run object, with no line ending; fails when the field is missing.
run_field() {
  "$python_command" -c 'import json, sys
value = json.load(sys.stdin).get(sys.argv[1])
if not isinstance(value, str) or not value:
    sys.exit("The workflow run has no " + sys.argv[1])
sys.stdout.write(value)' "$1" <<< "$run"
}
git fetch origin main
run=$(curl -fsS -H "Authorization: token $GITEA_TOKEN" \
  "$SERVER_URL/api/v1/repos/$REPOSITORY/actions/runs/$WORKFLOW_RUN")
head_sha=$(run_field head_sha)
if [[ "$head_sha" != "$SOURCE_COMMIT" ]]; then
  echo 'Workflow source commit mismatch' >&2
  exit 1
fi
generated_at=$(run_field created_at)
case "$WINDOWS_RESULT" in
  success) windows_arguments=(--windows-artifact "$RUNNER_TEMP/test-report-windows") ;;
  skipped) windows_arguments=(--windows-skipped) ;;
  *) echo "Unexpected Windows job result: $WINDOWS_RESULT" >&2; exit 1 ;;
esac
"$python_command" -B tools/generate_test_report.py "${windows_arguments[@]}" \
  --linux-artifact "$RUNNER_TEMP/test-report-linux" --commit "$SOURCE_COMMIT" \
  --run-id "$WORKFLOW_RUN" --generated-at "$generated_at" --output-path "$RUNNER_TEMP/TEST-REPORT.md"
# Commit on main's fetched tip even if code advanced since the measured commit.
git checkout -q --detach FETCH_HEAD
: > "$RUNNER_TEMP/coverage-decreases.txt"
if [[ -f TEST-REPORT.md ]]; then
  # The generator writes fixed-width UTC timestamps, so text order is creation order.
  report_timestamp() { sed -n 's/^Generated at: \(.*\) (workflow run creation time)\.$/\1/p' "$1"; }
  previous_at=$(report_timestamp TEST-REPORT.md)
  candidate_at=$(report_timestamp "$RUNNER_TEMP/TEST-REPORT.md")
  if [[ -z "$previous_at" || -z "$candidate_at" ]]; then
    echo 'Missing workflow run creation time in a generated test report' >&2
    exit 1
  fi
  if [[ "$candidate_at" < "$previous_at" ]]; then
    echo "Skipping older report ($candidate_at); main already has the $previous_at report."
    exit 0
  fi
  previous_arguments=(--previous TEST-REPORT.md)
else
  previous_arguments=()
fi
"$python_command" -B tools/coverage_decrease.py "${previous_arguments[@]}" --recorded tools/nightly-coverage-floors.json \
  --current "$RUNNER_TEMP/TEST-REPORT.md" | tr -d '\r' > "$RUNNER_TEMP/coverage-decreases.txt"
cp -- "$RUNNER_TEMP/TEST-REPORT.md" TEST-REPORT.md
printf 'publish=true\n' >> "$GITHUB_OUTPUT"
