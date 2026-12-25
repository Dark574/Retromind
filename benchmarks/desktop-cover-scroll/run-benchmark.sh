#!/bin/bash
set -euo pipefail

benchmark=$(cd -- "$(dirname -- "$0")" && pwd -P)
repo=$(cd -- "$benchmark/../.." && pwd -P)
if [[ ${1:-} != --in-run ]]; then
    exec "$repo/build/run-local.sh" -- bash "$benchmark/run-benchmark.sh" --in-run "$@"
fi
shift
[[ $# != 0 ]] || set -- 5000 20000
for count in "$@"; do
    [[ "$count" =~ ^[1-9][0-9]{1,4}$ && "$count" -ge 20 && "$count" -le 20000 ]] ||
        { echo "Expected a library size from 20 to 20000" >&2; exit 2; }
done

scratch="$RETROMIND_LOCAL_RUN_DIR"
evidence="$RETROMIND_LOCAL_REPORT_DIR"
source_dir="$scratch/source"
mkdir -- "$source_dir"
git -C "$repo" rev-parse HEAD > "$evidence/source-commit.txt"
git -C "$repo" archive HEAD | tar -xf - -C "$source_dir"
python3 "$repo/build/export-working-source.py" "$repo" "$source_dir" > "$evidence/working-files.tsv"
cp -- "$benchmark/BenchmarkProbe.cs" "$source_dir/BenchmarkProbe.cs"
python3 - "$source_dir/App.axaml.cs" <<'PY'
from pathlib import Path
import sys
path = Path(sys.argv[1])
source = path.read_text()
anchor = '                var dataLoadingTask = mainViewModel.LoadData();'
assert source.count(anchor) == 1, 'desktop startup hook has changed'
path.write_text(source.replace(anchor, anchor + '''
                if (Environment.GetEnvironmentVariable("RETROMIND_SCROLL_OUTPUT") is { } output)
                    mainWindow.Loaded += async (_, _) =>
                    {
                        await dataLoadingTask;
                        await ScrollBenchmark.Run(mainWindow, mainViewModel, output);
                    };
'''))
PY
(
    cd -- "$source_dir"
    dotnet build Retromind.csproj -c Release --nologo
)
for count in "$@"; do
    profile="$scratch/library-$count"
    output="$evidence/library-$count"
    mkdir -p -- "$profile"/{app,home,data,config,cache,state} "$output"
    cp -a -- "$source_dir/.build-work/dotnet/bin/Retromind/release_net10.0/." "$profile/app/"
    python3 "$benchmark/synthetic-fixture.py" "$profile/app" "$count"
    env -u APPIMAGE -u APPDIR -u DISPLAY -u WAYLAND_DISPLAY -u WAYLAND_SOCKET -u DBUS_SESSION_BUS_ADDRESS -u XAUTHORITY \
        HOME="$profile/home" XDG_DATA_HOME="$profile/data" XDG_CONFIG_HOME="$profile/config" XDG_CACHE_HOME="$profile/cache" \
        XDG_STATE_HOME="$profile/state" LANG=de_DE.UTF-8 LC_ALL=de_DE.UTF-8 \
        dbus-run-session -- bash "$benchmark/session-benchmark.sh" "$profile/app/Retromind.dll" "$output"
done
