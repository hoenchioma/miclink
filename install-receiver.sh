#!/bin/bash
# MicLink receiver installer for SteamOS (Steam Deck / Steam Machine) and other
# Linux desktops with PipeWire and Flatpak. Everything goes into your home
# folder; the read-only system is not touched and no sudo is needed.
#
#   Install / update (run in Konsole in Desktop Mode, or over SSH):
#     curl -fsSL https://github.com/hoenchioma/miclink/releases/latest/download/install-receiver.sh | bash
#   Install from a downloaded bundle:
#     bash install-receiver.sh ./miclink-receiver.flatpak
#   Uninstall:
#     bash install-receiver.sh --uninstall
set -euo pipefail

APP=io.github.hoenchioma.MicLink
SERVICE=miclink-receiver.service
UNIT="$HOME/.config/systemd/user/$SERVICE"
BUNDLE_URL=https://github.com/hoenchioma/miclink/releases/latest/download/miclink-receiver.flatpak

say() { printf '\033[1m==> %s\033[0m\n' "$*"; }

if [ "${1:-}" = "--uninstall" ]; then
    say "Stopping and removing MicLink receiver"
    systemctl --user disable --now "$SERVICE" 2>/dev/null || true
    flatpak kill "$APP" 2>/dev/null || true
    rm -f "$UNIT"
    systemctl --user daemon-reload
    flatpak --user uninstall -y --noninteractive "$APP" 2>/dev/null || true
    say "Done. (The Flatpak runtime is left installed; 'flatpak uninstall --unused' removes it.)"
    exit 0
fi

command -v flatpak >/dev/null || { echo "flatpak is required" >&2; exit 1; }
command -v systemctl >/dev/null || { echo "systemd is required" >&2; exit 1; }

TMP="$(mktemp -d)"; trap 'rm -rf "$TMP"' EXIT
if [ -n "${1:-}" ]; then
    BUNDLE="$1"
else
    say "Downloading the latest MicLink receiver"
    curl -fL --progress-bar -o "$TMP/miclink-receiver.flatpak" "$BUNDLE_URL"
    BUNDLE="$TMP/miclink-receiver.flatpak"
fi

say "Installing the Flatpak (for this user only)"
flatpak --user remote-add --if-not-exists flathub https://dl.flathub.org/repo/flathub.flatpakrepo
systemctl --user stop "$SERVICE" 2>/dev/null || true
flatpak kill "$APP" 2>/dev/null || true
flatpak --user install -y --noninteractive --reinstall --bundle "$BUNDLE"

say "Setting up the background service"
mkdir -p "$(dirname "$UNIT")"
cat > "$UNIT" <<EOF
[Unit]
Description=MicLink receiver (remote PC microphone as a PipeWire input)
After=pipewire.service pipewire-pulse.service
Wants=pipewire.service

[Service]
ExecStartPre=-/usr/bin/flatpak kill $APP
ExecStart=/usr/bin/flatpak run $APP
ExecStopPost=-/usr/bin/flatpak kill $APP
Restart=always
RestartSec=3

[Install]
WantedBy=default.target
EOF
systemctl --user daemon-reload
systemctl --user enable --now "$SERVICE"
sleep 2

if systemctl --user is-active --quiet "$SERVICE"; then
    say "MicLink receiver is running."
    TS_IP="$(ip -4 -o addr show tailscale0 2>/dev/null | awk '{print $4}' | cut -d/ -f1)"
    if [ -n "$TS_IP" ]; then
        echo "    Listening on Tailscale address $TS_IP, UDP port 47800."
        echo "    In the MicLink tray app on your PC, set Receiver to: $(uname -n) (or $TS_IP)"
    else
        echo "    Tailscale (tailscale0) is not up yet; the receiver will start listening as soon as it is."
    fi
    echo "    Logs: journalctl --user -f _COMM=python3   |   Uninstall: bash install-receiver.sh --uninstall"
else
    echo "The service did not start. See: journalctl --user -u $SERVICE" >&2
    exit 1
fi
