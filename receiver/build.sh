#!/bin/bash
# Builds the MicLink receiver as a single-file Flatpak bundle:
#   receiver/dist/miclink-receiver.flatpak
#
# Needs only `flatpak` and the org.freedesktop.Platform//26.08 runtime (no SDK,
# no flatpak-builder): the receiver is a Python script, and the runtime already
# ships python3 and pw-cat. The RNNoise plugin is downloaded from its upstream
# release and checked against a pinned SHA-256.
set -euo pipefail

APP=io.github.hoenchioma.MicLink
RUNTIME=org.freedesktop.Platform
BRANCH=26.08
RNNOISE_URL=https://github.com/werman/noise-suppression-for-voice/releases/download/v1.22/linux-rnnoise.zip
RNNOISE_SHA256=df97df45a4ce81709ec20db75d3f771e4fcad33c5b863d1c29a87e9a49f186aa

HERE="$(cd "$(dirname "$0")" && pwd)"
BUILD="$HERE/build"
DIST="$HERE/dist"
rm -rf "$BUILD"; mkdir -p "$BUILD" "$DIST"

if ! flatpak info "$RUNTIME//$BRANCH" >/dev/null 2>&1; then
    flatpak --user remote-add --if-not-exists flathub https://dl.flathub.org/repo/flathub.flatpakrepo
    flatpak --user install -y --noninteractive flathub "$RUNTIME//$BRANCH"
fi

echo "== RNNoise plugin"
curl -fsSL -o "$BUILD/rnnoise.zip" "$RNNOISE_URL"
echo "$RNNOISE_SHA256  $BUILD/rnnoise.zip" | sha256sum -c -
python3 -I -c "import sys, zipfile; zipfile.ZipFile(sys.argv[1]).extract('linux-rnnoise/ladspa/librnnoise_ladspa.so', sys.argv[2])" \
    "$BUILD/rnnoise.zip" "$BUILD"

echo "== Flatpak"
flatpak build-init "$BUILD/app" "$APP" "$RUNTIME" "$RUNTIME" "$BRANCH"
install -Dm755 "$HERE/miclink-receiver.py" "$BUILD/app/files/bin/miclink-receiver"
install -Dm755 "$BUILD/linux-rnnoise/ladspa/librnnoise_ladspa.so" "$BUILD/app/files/lib/miclink/librnnoise_ladspa.so"
install -Dm644 "$HERE/../LICENSE" "$BUILD/app/files/share/licenses/$APP/LICENSE"
flatpak build-finish "$BUILD/app" \
    --command=miclink-receiver \
    --share=network \
    --filesystem=xdg-run/pipewire-0 \
    --env=PYTHONUNBUFFERED=1
flatpak build-export "$BUILD/repo" "$BUILD/app" stable
flatpak build-bundle --runtime-repo=https://dl.flathub.org/repo/flathub.flatpakrepo \
    "$BUILD/repo" "$DIST/miclink-receiver.flatpak" "$APP" stable
ls -l "$DIST/miclink-receiver.flatpak"
