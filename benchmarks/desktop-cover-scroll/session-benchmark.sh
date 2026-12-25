#!/bin/bash
set -euo pipefail

assembly=$1
export RETROMIND_SCROLL_OUTPUT=$2
export RETROMIND_SCROLL_CAPTURE=${RETROMIND_SCROLL_CAPTURE:-1}
export XDG_RUNTIME_DIR WAYLAND_DISPLAY=wayland-retromind-scroll XDG_CURRENT_DESKTOP=KDE XDG_SESSION_TYPE=wayland
XDG_RUNTIME_DIR=$(mktemp -d /tmp/rm-scroll.XXXXXXXX)
compositor=
cleanup() {
    local status=$? compositor_status=0
    trap - EXIT
    if [[ -n "$compositor" ]]; then
        kill -TERM "$compositor" 2>/dev/null || true
        wait "$compositor" || compositor_status=$?
    fi
    if mountpoint -q "$XDG_RUNTIME_DIR/doc"; then fusermount3 -u "$XDG_RUNTIME_DIR/doc" || true; fi
    rm -rf -- "$XDG_RUNTIME_DIR"
    printf 'benchmark=%s compositor=%s\n' "$status" "$compositor_status" > "$RETROMIND_SCROLL_OUTPUT/status.txt"
    exit "$status"
}
trap cleanup EXIT
trap 'exit 143' TERM
trap 'exit 130' INT
kwin_wayland --virtual --width 2560 --height 1440 --scale 1 --no-lockscreen --no-global-shortcuts \
    --no-kactivities --socket "$WAYLAND_DISPLAY" > "$RETROMIND_SCROLL_OUTPUT/kwin.log" 2>&1 &
compositor=$!
for (( attempt=0; attempt<100; attempt++ )); do
    [[ -S "$XDG_RUNTIME_DIR/$WAYLAND_DISPLAY" ]] && break
    kill -0 "$compositor"
    sleep .1
done
[[ -S "$XDG_RUNTIME_DIR/$WAYLAND_DISPLAY" ]]
export QT_QPA_PLATFORM=wayland
dbus-update-activation-environment XDG_RUNTIME_DIR WAYLAND_DISPLAY XDG_CURRENT_DESKTOP XDG_SESSION_TYPE QT_QPA_PLATFORM
kscreen-doctor -o > "$RETROMIND_SCROLL_OUTPUT/display.txt"
cd -- "$(dirname -- "$assembly")"
timeout --kill-after=10s 120s unshare --user --map-current-user --net -- dotnet "$assembly" --avalonia-platform=wayland \
    > "$RETROMIND_SCROLL_OUTPUT/app.log" 2>&1
[[ -s "$RETROMIND_SCROLL_OUTPUT/timings.json" && ! -e "$RETROMIND_SCROLL_OUTPUT/ERROR.txt" ]]
