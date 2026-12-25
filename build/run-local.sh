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
report_root="${RETROMIND_LOCAL_REPORT_ROOT:-"$work_root/reports"}"
if [[ -L "$work_root/runs" ]]; then
    printf '%s\n' 'Refusing a symbolic link for the local runs directory.' >&2
    exit 2
fi
mkdir -p -- "$work_root/runs" "$report_root"
work_root=$(cd -- "$work_root" && pwd -P)
report_root=$(cd -- "$report_root" && pwd -P)
run_dir=$(mktemp -d "$work_root/runs/run-XXXXXXXX")
run_name=${run_dir##*/}
report_dir="$report_root/$run_name"
short_path=
child=
owns_report=false

cleanup() {
    local status=$? cleanup_status=0
    trap - EXIT
    if "$owns_report" && [[ -d "$report_dir" ]]; then
        if "$log_output" && [[ -f "$report_dir/run.log" ]] &&
            [[ -z $(find "$report_dir" -mindepth 1 -maxdepth 1 ! -name run.log -print -quit) ]]; then
            # Keep lone logs together. When a command produces other evidence,
            # keep its original report path and the accompanying log.
            if [[ ! -L "$report_root/logs" ]] && mkdir -p -- "$report_root/logs" &&
                ln -- "$report_dir/run.log" "$report_root/logs/$run_name.log"; then
                rm -- "$report_dir/run.log"
                printf 'Run log: %s\n' "$report_root/logs/$run_name.log"
            fi
        fi
        rmdir -- "$report_dir" 2>/dev/null || true
        if [[ -d "$report_dir" ]]; then printf 'Run reports: %s\n' "$report_dir"; fi
    fi
    rm -rf -- "$run_dir" || cleanup_status=$?
    if [[ -n "$short_path" ]]; then
        rmdir -- "$short_path" || cleanup_status=$?
    fi
    if (( status != 0 )); then exit "$status"; fi
    exit "$cleanup_status"
}

interrupted() {
    local signal=$1 status=$2
    trap '' INT TERM HUP
    if [[ -n "$child" ]]; then
        kill -s "$signal" -- "-$child" 2>/dev/null || kill -s "$signal" "$child" 2>/dev/null || true
        wait "$child" || true
    fi
    exit "$status"
}

trap cleanup EXIT
trap 'interrupted INT 130' INT
trap 'interrupted TERM 143' TERM
trap 'interrupted HUP 129' HUP

mkdir -- "$report_dir"
owns_report=true
mkdir -- "$run_dir/tmp"
export RETROMIND_LOCAL_RUN_DIR="$run_dir" RETROMIND_LOCAL_REPORT_DIR="$report_dir"
export TMPDIR="$run_dir/tmp" TMP="$run_dir/tmp" TEMP="$run_dir/tmp"

if "$short_tmp"; then
    short_path=$(mktemp -d /tmp/retromind-run.XXXXXXXX)
    # The short name is needed by Unix-domain sockets. Its contents reside on the work drive.
    set -- unshare --user --map-current-user --keep-caps --mount --propagation private /bin/sh -eu -c '
        disk_tmp=$1
        short_tmp=$2
        shift 2
        mount --bind "$disk_tmp" "$short_tmp"
        export TMPDIR="$short_tmp" TMP="$short_tmp" TEMP="$short_tmp"
        exec setpriv --bounding-set=-all --inh-caps=-all --ambient-caps=-all --no-new-privs "$@"
    ' sh "$TMPDIR" "$short_path" "$@"
fi

if "$log_output"; then
    printf 'Run log (while running): %s\n' "$report_dir/run.log"
    set -- bash -c 'set -o pipefail; log=$1; shift; "$@" 2>&1 | tee "$log"' bash "$report_dir/run.log" "$@"
fi

# Reset signals ignored by Bash when it starts a background job. Keep the
# original stdin and give this invocation its own process group for cancellation.
set +m
exec {run_input}<&0
setsid env --default-signal=INT,QUIT,TERM,HUP "$@" <&"$run_input" &
child=$!
wait "$child"
