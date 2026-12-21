#!/usr/bin/env bash
# Tests for scripts/sync_consumers.sh. Runs entirely against local fixture
# repositories built with git init, with every Gitea transport call stubbed, so
# it needs no network and no token. Run: bash scripts/sync_consumers.tests.sh
# One harness shares the isolated Git fixtures and transport doubles across the
# unit and end-to-end cases.
#
# The fixtures mirror the fleet layout that matters: the consumer sits beside
# MFTLib under one owner directory and pins it with the relative submodule url
# ../MFTLib.git, exactly as schoen/file-wizard and schoen/git-wizard do. That
# makes the relative-url resolution under test the real production shape rather
# than a stand-in for it.

set -u
set -o pipefail

SCRIPT_DIRECTORY="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT_PATH="$SCRIPT_DIRECTORY/sync_consumers.sh"

FIXTURE_ROOT="$(mktemp -d)"
FIXTURE_GITEA="$FIXTURE_ROOT/gitea"
FIXTURE_WORK="$FIXTURE_ROOT/work"
PR_LOG="$FIXTURE_ROOT/pull_requests.log"
RUN_STDOUT="$FIXTURE_ROOT/stdout.txt"
RUN_STDERR="$FIXTURE_ROOT/stderr.txt"
RUN_STATUS=0

TESTS_RUN=0
FAILURES=0
CURRENT_TEST=""

trap 'rm -rf "$FIXTURE_ROOT"' EXIT

# shellcheck source=scripts/sync_consumers.tests.assertions.sh
source "$SCRIPT_DIRECTORY/sync_consumers.tests.assertions.sh"
# shellcheck source=scripts/sync_consumers.tests.fixtures.sh
source "$SCRIPT_DIRECTORY/sync_consumers.tests.fixtures.sh"
# shellcheck source=scripts/sync_consumers.tests.doubles.sh
source "$SCRIPT_DIRECTORY/sync_consumers.tests.doubles.sh"
# shellcheck source=scripts/sync_consumers.tests.unit.sh
source "$SCRIPT_DIRECTORY/sync_consumers.tests.unit.sh"
# shellcheck source=scripts/sync_consumers.tests.pull_request_transport.sh
source "$SCRIPT_DIRECTORY/sync_consumers.tests.pull_request_transport.sh"
# shellcheck source=scripts/sync_consumers.tests.auto_bump.sh
source "$SCRIPT_DIRECTORY/sync_consumers.tests.auto_bump.sh"
# shellcheck source=scripts/sync_consumers.tests.main_run.sh
source "$SCRIPT_DIRECTORY/sync_consumers.tests.main_run.sh"
# shellcheck source=scripts/sync_consumers.tests.existing_branch.sh
source "$SCRIPT_DIRECTORY/sync_consumers.tests.existing_branch.sh"
# shellcheck source=scripts/sync_consumers.tests.hourly_batching.sh
source "$SCRIPT_DIRECTORY/sync_consumers.tests.hourly_batching.sh"
# shellcheck source=scripts/sync_consumers.tests.workflow.sh
source "$SCRIPT_DIRECTORY/sync_consumers.tests.workflow.sh"

# --- report -----------------------------------------------------------------

printf '\n%s\n' "sync_consumers.tests.sh: $TESTS_RUN tests, $FAILURES assertion failures"
if [ "$FAILURES" -ne 0 ]; then
	exit 1
fi
exit 0
