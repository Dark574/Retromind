#!/usr/bin/env bash
set -euo pipefail

short_tmp=false
log_output=true
while (( $# )); do
    case "$1" in
        --short-tmp) short_tmp=true ;;
        --no-log) log_output=false ;;
        --) shift; break ;;
        *) break ;;
    esac
    shift
done
if (( $# == 0 )); then
    printf '%s\n' 'Usage: build/run-local.sh [--short-tmp] [--no-log] -- command [arguments...]' >&2
    exit 2
fi

umask 077
project_root=$(cd -- "$(dirname -- "$0")/.." && pwd -P)
work_root="${RETROMIND_LOCAL_WORK_DIR:-"$project_root/.build-work/retromind-local"}"
mkdir -p -- "$work_root/runs" "$work_root/reports"
work_root=$(cd -- "$work_root" && pwd -P)
run_dir=$(mktemp -d "$work_root/runs/run-XXXXXXXX")
report_dir="$work_root/reports/${run_dir##*/}"
short_path=
cleanup() {
    rm -rf -- "$run_dir"
    if [[ -n "$short_path" ]]; then
        rmdir -- "$short_path"
    fi
    if [[ -d "$report_dir" ]]; then
        rmdir -- "$report_dir" 2>/dev/null || true
    fi
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP

mkdir -- "$run_dir/tmp" "$report_dir"
export RETROMIND_LOCAL_RUN_DIR="$run_dir" RETROMIND_LOCAL_REPORT_DIR="$report_dir"
export TMPDIR="$run_dir/tmp" TMP="$run_dir/tmp" TEMP="$run_dir/tmp"
if "$short_tmp"; then
    short_path=$(mktemp -d /tmp/retromind-run.XXXXXXXX)
fi

run_command() {
    if ! "$short_tmp"; then
        "$@"
        return
    fi

    # The short name is needed by Unix-domain sockets. Its contents reside on the work drive.
    unshare --user --map-current-user --keep-caps --mount --propagation private /bin/sh -eu -c '
        disk_tmp=$1
        short_tmp=$2
        shift 2
        mount --bind "$disk_tmp" "$short_tmp"
        export TMPDIR="$short_tmp" TMP="$short_tmp" TEMP="$short_tmp"
        exec setpriv --bounding-set=-all --inh-caps=-all --ambient-caps=-all --no-new-privs "$@"
    ' sh "$TMPDIR" "$short_path" "$@"
}

if "$log_output"; then
    printf 'Run log: %s\n' "$report_dir/run.log"
    run_command "$@" 2>&1 | tee "$report_dir/run.log"
else
    run_command "$@"
fi
