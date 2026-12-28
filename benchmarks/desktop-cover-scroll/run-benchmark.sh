#!/bin/bash
set -euo pipefail

benchmark=$(cd -- "$(dirname -- "$0")" && pwd -P)
repo=$(cd -- "$benchmark/../.." && pwd -P)
if [[ ${1:-} != --in-run ]]; then
    exec "$repo/build/run-local.sh" -- bash "$benchmark/run-benchmark.sh" --in-run "$@"
fi
shift
unset LD_PRELOAD

case ${1:-} in
    --suite) suite=matrix; shift ;;
    --smoke) suite=smoke; shift ;;
    *) suite=legacy ;;
esac
if [[ $suite == smoke ]]; then
    [[ $# -le 1 ]] || { echo 'Smoke accepts one library size.' >&2; exit 2; }
    [[ $# != 0 ]] || set -- 240
else
    [[ $# != 0 ]] || set -- 5000 20000
fi
sizes=("$@")
declare -A seen=()
for count in "${sizes[@]}"; do
    minimum=20
    [[ $suite == legacy ]] || minimum=240
    [[ "$count" =~ ^[1-9][0-9]{1,4}$ && "$count" -ge "$minimum" && "$count" -le 20000 && ! ${seen[$count]+present} ]] ||
        { echo "Expected unique library sizes from $minimum to 20000" >&2; exit 2; }
    seen[$count]=1
done

scratch=${RETROMIND_LOCAL_RUN_DIR:?Run through build/run-local.sh}
evidence=${RETROMIND_LOCAL_REPORT_DIR:?Run through build/run-local.sh}
source_dir="$scratch/source"
source_benchmark="$source_dir/benchmarks/desktop-cover-scroll"
mkdir -- "$source_dir"
git -C "$repo" rev-parse HEAD > "$evidence/source-commit.txt"
git -C "$repo" status --short --branch > "$evidence/git-status.txt"
git -C "$repo" archive HEAD | tar -xf - -C "$source_dir"
python3 "$repo/build/export-working-source.py" "$repo" "$source_dir" > "$evidence/working-files.tsv"
printf '%s\n' "$suite" > "$evidence/series.txt"
(
    cd -- "$source_dir"
    sha256sum benchmarks/desktop-cover-scroll/{BenchmarkProbe.cs,run-benchmark.sh,session-benchmark.sh,synthetic-fixture.py,analyze-benchmark.py}
) > "$evidence/benchmark-sources.sha256"
(
    uname -srm
    dotnet --info
    python3 --version
    python3 -c 'from PIL import Image; print("Pillow", Image.__version__)'
    lscpu
    taskset -pc $$
) > "$evidence/host.txt"
cp -- "$source_benchmark/BenchmarkProbe.cs" "$source_dir/BenchmarkProbe.cs"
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
export NUGET_PACKAGES=${NUGET_PACKAGES:-$HOME/.nuget/packages}
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
mkdir -- "$scratch/build-home"
build_status=0
(
    cd -- "$source_dir"
    env HOME="$scratch/build-home" DOTNET_CLI_HOME="$scratch/build-home" XDG_CONFIG_HOME="$scratch/build-home/config" \
        XDG_CACHE_HOME="$scratch/build-home/cache" XDG_DATA_HOME="$scratch/build-home/data" \
        dotnet build Retromind.csproj -c Release --nologo -p:NuGetAudit=false
) > "$evidence/build.log" 2>&1 || build_status=$?
printf 'build\t%s\n' "$build_status" > "$evidence/exitcodes.tsv"
cat "$evidence/build.log"
(( build_status == 0 )) || exit "$build_status"
binary="$source_dir/.build-work/dotnet/bin/Retromind/release_net10.0"
sha256sum "$binary/Retromind.dll" > "$evidence/binary.sha256"

plan="$evidence/plan.tsv"
printf 'kind\tstock\tcount\trepeat\torder\tdirectory\n' > "$plan"
add_run() {
    local kind=$1 stock=$2 count=$3 repeat=$4 order=$5 directory=$6
    printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$kind" "$stock" "$count" "$repeat" "$order" "$directory" >> "$plan"
}
case $suite in
    legacy)
        for count in "${sizes[@]}"; do
            add_run timing standard "$count" 1 2D "library-$count"
            if [[ ${RETROMIND_SCROLL_CAPTURE:-1} == 1 ]]; then
                add_run control standard "$count" 1 2D "library-$count/control"
            fi
        done
        ;;
    smoke)
        add_run timing mixed "${sizes[0]}" 1 2D,3D smoke/timing
        add_run memory mixed "${sizes[0]}" 1 2D,3D smoke/memory
        if [[ ${RETROMIND_SCROLL_CAPTURE:-1} == 1 ]]; then
            add_run control mixed "${sizes[0]}" 1 2D,3D smoke/control
        fi
        ;;
    matrix)
        for repeat in 1 2 3; do
            index=0
            for count in "${sizes[@]}"; do
                for stock in standard mixed; do
                    order=2D,3D
                    if (( (repeat + index) % 2 == 0 )); then order=3D,2D; fi
                    add_run timing "$stock" "$count" "$repeat" "$order" "timing/$stock/$count/$repeat"
                    index=$((index+1))
                done
            done
        done
        for kind in memory control; do
            for count in "${sizes[@]}"; do
                for stock in standard mixed; do
                    add_run "$kind" "$stock" "$count" 1 2D,3D "$kind/$stock/$count/1"
                done
            done
        done
        ;;
esac

run_profile() {
    local count=$1 stock=$2 kind=$3 order=$4 relative=$5
    local profile="$scratch/profile" output="$evidence/$relative"
    mkdir -p -- "$profile"/{app,home,data,config,cache,state} "$output" || return
    cp -a -- "$binary/." "$profile/app/" || return
    python3 "$source_benchmark/synthetic-fixture.py" "$profile/app" "$count" --stock "$stock" \
        --manifest "$output/fixture.json" > "$output/fixture.log" 2>&1 || return
    env -u APPIMAGE -u APPDIR -u DISPLAY -u WAYLAND_DISPLAY -u WAYLAND_SOCKET -u DBUS_SESSION_BUS_ADDRESS -u XAUTHORITY \
        -u SESSION_MANAGER -u RETROMIND_SCREENSCRAPER_DEVELOPER_ID -u RETROMIND_SCREENSCRAPER_DEVELOPER_PASSWORD \
        HOME="$profile/home" XDG_DATA_HOME="$profile/data" XDG_CONFIG_HOME="$profile/config" XDG_CACHE_HOME="$profile/cache" \
        XDG_STATE_HOME="$profile/state" LANG=de_DE.UTF-8 LC_ALL=de_DE.UTF-8 \
        RETROMIND_SCROLL_KIND="$kind" RETROMIND_SCROLL_STOCK="$stock" RETROMIND_SCROLL_ORDER="$order" RETROMIND_SCROLL_COUNT="$count" \
        dbus-run-session -- bash "$source_benchmark/session-benchmark.sh" "$profile/app/Retromind.dll" "$output" \
        < /dev/null > "$output/session.log" 2>&1
}

status=0
printf 'directory\texitcode\n' > "$evidence/processes.tsv"
{
    read -r _
    while IFS=$'\t' read -r kind stock count repeat order relative; do
        printf 'Running %s %s %s #%s (%s)\n' "$kind" "$stock" "$count" "$repeat" "$order"
        code=0
        run_profile "$count" "$stock" "$kind" "$order" "$relative" || code=$?
        printf '%s\t%s\n' "$relative" "$code" | tee -a "$evidence/processes.tsv"
        if (( code != 0 )); then status=$code; fi
        rm -rf -- "$scratch/profile"
    done
} < "$plan"

analysis_status=0
python3 "$source_benchmark/analyze-benchmark.py" "$evidence" || analysis_status=$?
printf 'analysis\t%s\n' "$analysis_status" >> "$evidence/exitcodes.tsv"
if (( status != 0 )); then exit "$status"; fi
exit "$analysis_status"
