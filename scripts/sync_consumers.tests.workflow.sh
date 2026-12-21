#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2153,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Workflow trigger and job wiring.
# Sourced by scripts/sync_consumers.tests.sh.

# --- workflow trigger and job wiring ----------------------------------------

# The fan-out must run on its hourly schedule as well as on manual dispatch.
# Fixed spelling of the whole on: block, so a dispatch-only workflow fails here
# instead of silently never bumping, and no push trigger can come back.
start_test "sync workflow runs hourly and on dispatch in one serialized writer job"
WORKFLOW_TEXT="$(tr -d '\r' <"$SCRIPT_DIRECTORY/../.gitea/workflows/sync-consumers.yml")"
WORKFLOW_EXECUTABLE="$(printf '%s\n' "$WORKFLOW_TEXT" | grep -v '^[[:space:]]*#')"
assert_contains "$WORKFLOW_EXECUTABLE" "on:
  schedule:
    - cron: '41 * * * *'
  workflow_dispatch:

permissions:" "workflow declares only the hourly schedule and dispatch"
assert_not_contains "$WORKFLOW_EXECUTABLE" "  push:" "no push trigger"
assert_not_contains "$WORKFLOW_EXECUTABLE" "sleep" "no job waits on a runner"
assert_not_contains "$WORKFLOW_EXECUTABLE" "$(printf '\nconcurrency:\n')" "no workflow-level concurrency group"
assert_contains "$WORKFLOW_EXECUTABLE" "    if: github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off'" "scheduled runs follow the NIGHTLY_CI switch"
assert_contains_block "$WORKFLOW_EXECUTABLE" "the writer job serializes and never cancels an active writer" <<'EOF'
    concurrency:
      group: sync-consumers-fan-out-${{ github.ref }}
      cancel-in-progress: false
EOF
assert_equals "  fan-out:" "$(printf '%s\n' "$WORKFLOW_EXECUTABLE" | sed -n '/^jobs:$/,$p' | grep '^  [a-z-]*:$')" "fan-out is the only job"
assert_contains_block "$WORKFLOW_EXECUTABLE" "only exact main is eligible, compared case-sensitively" <<'EOF'
          SYNC_REF: ${{ github.ref }}
        run: |
          set -euo pipefail
          if [ "$SYNC_REF" = refs/heads/main ]; then
            printf 'eligible=true\n' >> "$GITHUB_OUTPUT"
EOF
assert_contains_block "$WORKFLOW_EXECUTABLE" "the pin is main's tip read after writer admission" <<'EOF'
          tip="$(git ls-remote --exit-code origin refs/heads/main)"
EOF
assert_contains_block "$WORKFLOW_EXECUTABLE" "the dry run decides whether the tick writes and skips same-pin refresh on schedule" <<'EOF'
          SYNC_EVENT_NAME: ${{ github.event_name }}
        run: |
          set +e -uo pipefail
          extra_args=()
          if [ "$SYNC_EVENT_NAME" = schedule ]; then
            extra_args+=(--skip-unchanged-open-bumps)
          fi
          bash scripts/sync_consumers.sh --dry-run "${extra_args[@]}" "$PIN_SHA"
          case $? in
          0) printf 'write=false\n' >> "$GITHUB_OUTPUT" ;;
          3) printf 'write=true\n' >> "$GITHUB_OUTPUT" ;;
          *) exit 1 ;;
EOF
assert_contains "$WORKFLOW_EXECUTABLE" "      - name: Test the sync script
        if: steps.decide.outputs.write == 'true'
        run: bash scripts/sync_consumers.tests.sh" "the sync tests run before any write"
assert_contains_block "$WORKFLOW_EXECUTABLE" "the write step runs only after the dry run and the tests, skipping same-pin refresh on schedule" <<'EOF'
        if: steps.decide.outputs.write == 'true'
        env:
          GITEA_TOKEN: ${{ secrets.MFTLIB_SYNC_TOKEN }}
          GITEA_URL: ${{ github.server_url }}
          PIN_SHA: ${{ steps.pin.outputs.sha }}
          SYNC_EVENT_NAME: ${{ github.event_name }}
        run: |
          set -euo pipefail
          extra_args=()
          if [ "$SYNC_EVENT_NAME" = schedule ]; then
            extra_args+=(--skip-unchanged-open-bumps)
          fi
          bash scripts/sync_consumers.sh "${extra_args[@]}" "$PIN_SHA"
EOF
assert_equals "2" "$(printf '%s\n' "$WORKFLOW_EXECUTABLE" | grep -c 'MFTLIB_SYNC_TOKEN')" "MFTLIB_SYNC_TOKEN stays confined to the dry-run and write steps"
