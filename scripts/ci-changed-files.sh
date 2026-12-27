#!/usr/bin/env bash
source "$(dirname "${BASH_SOURCE[0]}")/changed-files.sh" || exit 2

ci_changed_paths() {
    local base="${GITHUB_BASE_REF:-}"
    [[ -n "$base" && "$base" != -* ]] || return 1
    # Full history on both sides, so the three-dot diff below can find the merge base: paths the base gained
    # since the branch point must not count, and a failed lookup selects the full run.
    local unshallow=()
    if [[ "$(git rev-parse --is-shallow-repository)" == true ]]; then unshallow=(--unshallow); fi
    git fetch --no-tags ${unshallow[@]+"${unshallow[@]}"} origin "$base" >&2 || return 1
    git diff --no-renames --name-only FETCH_HEAD...HEAD --
}

# Prints the id of the merge-train run that verified this exact tree, or nothing; only a push to main looks, and any
# failure prints nothing so every gate runs (tools/verified_tree.py explains each refusal on standard error).
ci_verified_tree_run() {
    [[ "${GITHUB_EVENT_NAME:-}" == push && "${GITHUB_REF:-}" == refs/heads/main ]] || return 0
    if [[ -n "${TIMING_REPORT_SHA:-}" ]]; then
        printf 'The test timing reporter is configured; running this job in full without reuse.\n' >&2
        return 0
    fi
    local interpreter
    for interpreter in python3 python; do
        if "$interpreter" -c 'import sys' > /dev/null 2>&1; then
            "$interpreter" "$(dirname "${BASH_SOURCE[0]}")/../tools/verified_tree.py" || true
            return 0
        fi
    done
    printf 'No Python interpreter; not reusing an earlier run.\n' >&2
}

# Writes verified_run (the reused merge-train run id, empty otherwise), skip_build, pin_only (every changed path is the aislop pin file) and one run_<scope> per tooling self-test scope; any failure selects every scope.
ci_changed_files_main() {
    local changed classification selection pin_only_verdict skip_build=false pin_only=false scope value outputs verified_run=''
    local selected=" ${changed_files_all_path_scopes[*]} "
    if [[ "${GITHUB_EVENT_NAME:-}" != pull_request ]]; then
        printf 'Path filtering applies only to pull requests; running the job in full.\n' >&2
        verified_run="$(ci_verified_tree_run)"
        if [[ "$verified_run" =~ ^[0-9]+$ ]]; then
            # An identical tree already passed every step of this workflow on a merge-train run: the main push
            # reports the same success without repeating the build and tests.
            skip_build=true
            selected=' '
        else
            verified_run=''
        fi
    elif changed="$(ci_changed_paths)"; then
        printf 'Changed files:\n%s\n' "$changed" >&2
        if classification="$(changed_files_skip_build <<< "$changed")" &&
            selection="$(changed_files_path_scopes <<< "$changed")" &&
            pin_only_verdict="$(changed_files_pin_only <<< "$changed")"; then
            if [[ "$classification" == true ]]; then
                skip_build=true
            fi
            if [[ "$pin_only_verdict" == true ]]; then
                pin_only=true
            fi
            selected=" ${selection//$'\n'/ } "
        else
            printf 'Changed-file classification failed; running the job in full.\n' >&2
        fi
    else
        printf 'Changed-file inspection unavailable or failed; running the job in full.\n' >&2
    fi
    if [[ -z "${GITHUB_OUTPUT:-}" ]]; then
        printf 'GITHUB_OUTPUT is required.\n' >&2
        return 1
    fi
    outputs="verified_run=$verified_run"$'\n'"skip_build=$skip_build"$'\n'"pin_only=$pin_only"
    for scope in "${changed_files_all_path_scopes[@]}"; do
        value=false
        if [[ "$selected" == *" $scope "* ]]; then value=true; fi
        outputs+=$'\n'"run_${scope//-/_}=$value"
    done
    printf '%s\n' "$outputs" >> "$GITHUB_OUTPUT" || return 1
    printf '%s\n' "$outputs"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    ci_changed_files_main
fi
