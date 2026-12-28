#!/bin/bash
set -euo pipefail

assembly=$1
export RETROMIND_SCROLL_OUTPUT=$2
export XDG_RUNTIME_DIR WAYLAND_DISPLAY=wayland-retromind-scroll XDG_CURRENT_DESKTOP=KDE XDG_SESSION_TYPE=wayland
XDG_RUNTIME_DIR=$(mktemp -d /tmp/rm-scroll.XXXXXXXX)
compositor=
app_status=not-run
cleanup() {
    local status=$? compositor_status=not-run
    trap - EXIT
    if [[ -n "$compositor" ]]; then
        kill -TERM "$compositor" 2>/dev/null || true
        compositor_status=0
        wait "$compositor" || compositor_status=$?
    fi
    if mountpoint -q "$XDG_RUNTIME_DIR/doc"; then fusermount3 -u "$XDG_RUNTIME_DIR/doc" || true; fi
    rm -rf -- "$XDG_RUNTIME_DIR"
    printf 'benchmark=%s compositor=%s app=%s\n' "$status" "$compositor_status" "$app_status" > "$RETROMIND_SCROLL_OUTPUT/status.txt"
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
python3 - "$RETROMIND_SCROLL_OUTPUT/display.txt" <<'PY'
from pathlib import Path
import re
import sys
text = re.sub(r'\x1b\[[0-9;]*m', '', Path(sys.argv[1]).read_text())
if (len(re.findall(r'^Output:', text, re.M)) != 1 or 'Virtual-' not in text or
        not re.search(r'2560x1440@60(?:\.0+)?\*', text) or
        not re.search(r'^\s*Geometry:\s+0,0 2560x1440\s*$', text, re.M) or
        not re.search(r'^\s*Scale:\s+1(?:\.0+)?\s*$', text, re.M) or
        not re.search(r'^\s*enabled\s*$', text, re.M)):
    raise SystemExit('Expected one enabled virtual output at 2560×1440, 60 Hz and scale 1.')
PY
cd -- "$(dirname -- "$assembly")"
app_status=0
timeout --kill-after=10s 240s unshare --user --map-current-user --net -- dotnet "$assembly" --avalonia-platform=wayland \
    > "$RETROMIND_SCROLL_OUTPUT/app.log" 2>&1 || app_status=$?
(( app_status == 0 )) || exit "$app_status"
[[ -s "$RETROMIND_SCROLL_OUTPUT/timings.json" && ! -e "$RETROMIND_SCROLL_OUTPUT/ERROR.txt" ]]
