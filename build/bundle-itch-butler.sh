#!/bin/sh
set -eu
umask 022

. "$1"
launcher_source="$2"
output="$3"
temp_dir=$(mktemp -d)
trap 'rm -rf "$temp_dir"' EXIT
bin="$output/tools/bin"
licenses="$output/butler-licenses"
mkdir -p "$bin" "$licenses"

fetch_verified() {
  curl --proto '=https' --proto-redir '=https' --fail --location --retry 3 --connect-timeout 15 \
    --max-time 120 --silent --show-error --output "$2" "$1"
  printf '%s  %s\n' "$3" "$2" | sha256sum --check --strict
}

fetch_verified "https://broth.itch.zone/butler/linux-amd64/$BUTLER_VERSION/archive/default" \
  "$temp_dir/butler.zip" "$BUTLER_ARCHIVE_SHA256"
"$bin/7zz" x -y -bd -o"$temp_dir/extract" "$temp_dir/butler.zip" butler libc7zip.so 7z.so >/dev/null
install -m 0755 "$temp_dir/extract/butler" "$bin/butler"
install -m 0644 "$temp_dir/extract/libc7zip.so" "$temp_dir/extract/7z.so" "$bin/"
cc -std=c11 -O2 -Wall -Wextra -Werror -s "$launcher_source" -o "$bin/retromind-butler-launch"

fetch_verified "https://codeload.github.com/itchio/butler/tar.gz/refs/tags/v$BUTLER_VERSION" \
  "$temp_dir/butler-source.tar.gz" "$BUTLER_SOURCE_SHA256"
fetch_verified "https://codeload.github.com/itchio/libc7zip/tar.gz/$BUTLER_LIBC7ZIP_COMMIT" \
  "$licenses/libc7zip-source.tar.gz" "$BUTLER_LIBC7ZIP_SOURCE_SHA256"
fetch_verified "https://www.7-zip.org/a/7z$(printf '%s' "$BUTLER_7ZIP_VERSION" | tr -d .)-src.tar.xz" \
  "$licenses/7zip-source.tar.xz" "$BUTLER_7ZIP_SOURCE_SHA256"

tar -xOzf "$temp_dir/butler-source.tar.gz" "butler-$BUTLER_VERSION/LICENSE" > "$licenses/Butler.MIT.txt"
tar -xOzf "$licenses/libc7zip-source.tar.gz" "libc7zip-$BUTLER_LIBC7ZIP_COMMIT/LICENSE" > "$licenses/libc7zip.MIT.txt"
tar -xOzf "$licenses/libc7zip-source.tar.gz" "libc7zip-$BUTLER_LIBC7ZIP_COMMIT/vendor/lib7zip/COPYING" > "$licenses/lib7zip.MPL-2.0.txt"
for notice in License.txt copying.txt unRarLicense.txt; do
  tar -xOJf "$licenses/7zip-source.tar.xz" "DOC/$notice" > "$licenses/7zip-$notice"
done
printf '%s\n' "Butler $BUTLER_VERSION source: https://github.com/itchio/butler/tree/$BUTLER_COMMIT" \
  "libc7zip and lib7zip source: https://github.com/itchio/libc7zip/tree/$BUTLER_LIBC7ZIP_COMMIT" \
  "7-Zip $BUTLER_7ZIP_VERSION source: https://www.7-zip.org/" > "$licenses/Source.txt"

version_output=$("$bin/butler" -V 2>&1)
case "$version_output" in
  "v$BUTLER_VERSION,"*"ref $BUTLER_COMMIT") printf '%s\n' "$version_output" ;;
  *) printf '%s\n' 'Unexpected Butler build identity.' >&2; exit 1 ;;
esac
