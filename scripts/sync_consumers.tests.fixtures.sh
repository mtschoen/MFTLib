#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2153,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# Fixture repositories and the one-time setup of the shared MFTLib history.
# Sourced by scripts/sync_consumers.tests.sh.

# --- fixtures ---------------------------------------------------------------

seed_bare_repo() {
	# seed_bare_repo <name>: create a bare repo with one commit on main.
	local name="$1"
	local bare="$FIXTURE_GITEA/schoen/$name.git"
	local work="$FIXTURE_WORK/$name-seed"
	mkdir -p "$FIXTURE_GITEA/schoen"
	git init -q --bare --initial-branch=main "$bare"
	git clone -q "$bare" "$work" 2>/dev/null
	(
		cd "$work" || exit 1
		git config user.name fixture
		git config user.email fixture@example.invalid
		echo seeded >README.md
		git add README.md
		git commit -qm "seed $name"
		git push -q origin HEAD:refs/heads/main
	)
}

append_mftlib_commit() {
	# append_mftlib_commit <text> [path]: add a commit to the fixture and echo its sha.
	# The default path is a consumer input (scripts/consumer_inputs.txt), so a
	# default commit always warrants a bump.
	local work="$FIXTURE_WORK/mftlib-work" path="${2:-MFTLib/history.txt}"
	if [ ! -d "$work" ]; then
		git clone -q "$FIXTURE_GITEA/schoen/MFTLib.git" "$work"
	fi
	(
		cd "$work" || exit 1
		git config user.name fixture
		git config user.email fixture@example.invalid
		mkdir -p "$(dirname "$path")"
		printf '%s\n' "$1" >>"$path"
		git add "$path"
		git commit -qm "change: $1"
		git push -q origin HEAD:refs/heads/main
		git rev-parse HEAD
	)
}

make_consumer() {
	# make_consumer <name> <gitlink_sha> <submodule_url>
	local name="$1" gitlink_sha="$2" submodule_url="$3"
	local work="$FIXTURE_WORK/$name-work"
	CONSUMER_NAMES+="$name "
	seed_bare_repo "$name"
	git clone -q "$FIXTURE_GITEA/schoen/$name.git" "$work" 2>/dev/null
	(
		cd "$work" || exit 1
		git config user.name fixture
		git config user.email fixture@example.invalid
		printf '[submodule "external/MFTLib"]\n\tpath = external/MFTLib\n\turl = %s\n' \
			"$submodule_url" >.gitmodules
		mkdir -p external
		git add .gitmodules
		git update-index --add --cacheinfo "160000,$gitlink_sha,external/MFTLib"
		git commit -qm "pin MFTLib at ${gitlink_sha:0:12}"
		git push -q origin HEAD:refs/heads/main
	)
}

make_plain_repo() {
	# make_plain_repo <name> [pin_sha]: a repo with no submodule. With pin_sha it
	# also carries a legacy .mftlib/pin file, the shape issue #194 reported.
	local name="$1" pin_sha="${2:-}"
	local work="$FIXTURE_WORK/$name-work"
	seed_bare_repo "$name"
	git clone -q "$FIXTURE_GITEA/schoen/$name.git" "$work" 2>/dev/null
	(
		cd "$work" || exit 1
		git config user.name fixture
		git config user.email fixture@example.invalid
		if [ -n "$pin_sha" ]; then
			mkdir -p .mftlib
			printf '%s\n' "$pin_sha" >.mftlib/pin
			git add .mftlib/pin
			git commit -qm "legacy pin file only"
			git push -q origin HEAD:refs/heads/main
		fi
	)
}

CONSUMER_NAMES=""

gitlink_of() {
	# gitlink_of <name> <branch>: echo the sha the external/MFTLib gitlink records.
	git --git-dir="$FIXTURE_GITEA/schoen/$1.git" ls-tree "$2" -- external/MFTLib | awk '{print $3}'
}

subject_of() {
	# subject_of <name> <branch>: echo the branch tip's commit subject.
	git --git-dir="$FIXTURE_GITEA/schoen/$1.git" log -1 --format=%s "$2"
}

# --- setup ------------------------------------------------------------------

mkdir -p "$FIXTURE_GITEA/schoen" "$FIXTURE_WORK"
seed_bare_repo MFTLib
OLD_SHA="$(append_mftlib_commit first)"
NEW_SHA="$(append_mftlib_commit second)"

# Probe mode for the isolation regression test: report who authored the seeded
# fixture history, then stop before any other test runs.
if [ "${1:-}" = "--print-fixture-identity" ]; then
	git --git-dir="$FIXTURE_GITEA/schoen/MFTLib.git" log -1 \
		--format='%an <%ae> / %cn <%ce>' main
	exit 0
fi

# shellcheck source=scripts/sync_consumers.sh
source "$SCRIPT_PATH"

GITEA_URL="$FIXTURE_GITEA"
GITEA_OWNER="schoen"
SELF_REPO="MFTLib"
export GITEA_TOKEN="fixture-token"
SELF_REPO_URL="$GITEA_URL/$GITEA_OWNER/$SELF_REPO"
# mktemp paths can contain uppercase, and normalize_repo_url lowercases, so
# expected values have to be lowercased the same way.
FIXTURE_GITEA_LOWER="$(printf '%s' "$FIXTURE_GITEA" | tr '[:upper:]' '[:lower:]')"
