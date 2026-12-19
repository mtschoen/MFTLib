#!/usr/bin/env bash
set -euo pipefail
git fetch origin main
run=$(curl -fsS -H "Authorization: token $GITEA_TOKEN" \
  "$SERVER_URL/api/v1/repos/$REPOSITORY/actions/runs/$WORKFLOW_RUN")
if [[ $(jq -er '.head_sha' <<< "$run") != "$SOURCE_COMMIT" ]]; then
  echo 'Workflow source commit mismatch' >&2
  exit 1
fi
generated_at=$(jq -er '.created_at' <<< "$run")
case "$WINDOWS_RESULT" in
  success) windows_arguments=(--windows-artifact "$RUNNER_TEMP/test-report-windows") ;;
  skipped) windows_arguments=(--windows-skipped) ;;
  *) echo "Unexpected Windows job result: $WINDOWS_RESULT" >&2; exit 1 ;;
esac
python3 -B tools/generate_test_report.py "${windows_arguments[@]}" \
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
python3 -B tools/coverage_decrease.py "${previous_arguments[@]}" --recorded tools/nightly-coverage-floors.json \
  --current "$RUNNER_TEMP/TEST-REPORT.md" > "$RUNNER_TEMP/coverage-decreases.txt"
cp -- "$RUNNER_TEMP/TEST-REPORT.md" TEST-REPORT.md
printf 'publish=true\n' >> "$GITHUB_OUTPUT"
