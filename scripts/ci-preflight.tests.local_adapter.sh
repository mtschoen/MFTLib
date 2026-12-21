#!/usr/bin/env bash
# shellcheck disable=SC1091,SC2034,SC2154,SC2329  # state and stubs are shared with the sourcing harness
# The local changed-paths adapter and a real merge-base checkout.
# Sourced by scripts/ci-preflight.tests.sh.

# Exercise the real local input adapter, replacing only its Git boundary.
for scenario in allowed untracked-source diff-failure untracked-failure; do
    : > "$git_log"
    preflight_changed_paths() { real_preflight_changed_paths "$@"; }
    preflight_platform() { printf 'windows'; }
    preflight_execute() { printf 'EXECUTED %s\n' "$1"; }
    git() {
        printf '%s\n' "$*" >> "$git_log"
        case "$1" in
            diff)
                printf 'docs/tracked.md\n'
                [[ "$scenario" != diff-failure ]] ;;
            ls-files)
                if [[ "$scenario" == untracked-source ]]; then
                    printf 'new.cs\n'
                else
                    printf 'docs/untracked.md\n'
                fi
                [[ "$scenario" != untracked-failure ]] ;;
            *) printf 'Unexpected git command: %s\n' "$*" >&2; return 97 ;;
        esac
    }
    preflight_main --changed-from main > "$capture"
    assert_equal 0 "$?"
    unset -f git
    read_capture output "$capture"
    if [[ "$scenario" == allowed ]]; then
        assert_contains "$output" 'SKIP windows: workflow docs-only/pin-only filter'
    else
        assert_contains "$output" 'PASS windows'
    fi
    if [[ "$scenario" == diff-failure ]]; then
        read_capture git_calls "$git_log"
        assert_equal 'diff --no-renames --name-only main --' "$git_calls"
    else
        read_capture git_calls "$git_log"
        assert_equal $'diff --no-renames --name-only main --\nls-files --others --exclude-standard' "$git_calls"
    fi
    if [[ "$scenario" == *failure ]]; then
        assert_contains "$output" 'changed-file inspection failed; running all gates'
    fi
done

# Real Git on purpose, no doubles: a pin-only branch that is behind its base reads as pin-only, and base-side paths never count.
# The bare origin and the shallow clone model the runner checkout; the base advances after the branch point.
merge_base_root="$scratch/merge-base"
mkdir -p "$merge_base_root"
git_identity=(-c user.name=ci-test -c user.email=ci-test@example.invalid -c commit.gpgsign=false)
git init -q --bare -b main "$merge_base_root/origin.git"
git clone -q "$merge_base_root/origin.git" "$merge_base_root/work" 2> /dev/null
mkdir -p "$merge_base_root/work/.aislop"
printf 'old\n' > "$merge_base_root/work/.aislop/fork-commit"
printf 'one\n' > "$merge_base_root/work/README.md"
git -C "$merge_base_root/work" add -A
git -C "$merge_base_root/work" "${git_identity[@]}" commit -q -m base
git -C "$merge_base_root/work" push -q origin main 2> /dev/null
git -C "$merge_base_root/work" checkout -q -b bump
printf 'new\n' > "$merge_base_root/work/.aislop/fork-commit"
git -C "$merge_base_root/work" "${git_identity[@]}" commit -q -am bump
git -C "$merge_base_root/work" push -q origin bump 2> /dev/null
git -C "$merge_base_root/work" checkout -q main
printf 'two\n' > "$merge_base_root/work/base-side.cs"
git -C "$merge_base_root/work" add -A
git -C "$merge_base_root/work" "${git_identity[@]}" commit -q -m 'base moves ahead'
git -C "$merge_base_root/work" push -q origin main 2> /dev/null
git clone -q --depth=1 --branch bump "file://$merge_base_root/origin.git" "$merge_base_root/runner" 2> /dev/null
# The subshell keeps the cd and the re-sourced detector out of this shell.
behind_paths="$(
    cd "$merge_base_root/runner" || exit 2
    GITHUB_BASE_REF=main
    source "$root/scripts/ci-changed-files.sh" || exit 2
    ci_changed_paths 2> /dev/null
)"
assert_equal '.aislop/fork-commit' "$behind_paths"
changed_files_pin_only <<< "$behind_paths" > "$capture"
read_capture decision "$capture"
assert_equal true "$decision"
