# MicLink

A small hobby project to get my PC's microphone onto my Steam Machine while I'm
streaming games from it.

## Why I made this

I play games on my Steam Machine from my laptop using Steam Link. Video and game sound
come through fine, but my mic never did: Steam Link has a "microphone pass-through"
option, yet on the Steam Machine side Steam just says **"No input devices detected"**.
It turns out that when a SteamOS device is the one *hosting* the stream, it never creates
a virtual microphone for the client (Windows hosts get a "Steam Streaming Microphone",
SteamOS doesn't). So no voice chat in games.

So I wrote MicLink. It sends my mic to the Steam Machine separately, alongside Steam Link
(or any other game streaming app), and the Steam Machine sees it as a normal mic that
games and voice chat can use. No fiddling each time: it starts sending when Steam Link
opens and stops when it closes.

```
 Windows PC                                         Steam Deck / Steam Machine
┌──────────────────────────┐                       ┌────────────────────────────────┐
│ mic ──► MicLink tray app │ ─ UDP over LAN/VPN ─► │ MicLink receiver (Flatpak)     │
│  (while Steam Link runs) │                       │  └─► "<PC name> Mic" input     │
└──────────────────────────┘                       └────────────────────────────────┘
```

It's built for my own setup (a Windows laptop and a Steam Machine, should work the same on
a Steam Deck), so expect some rough edges. Issues and PRs are welcome.

## What it does

- A **tray app on Windows** captures your mic and sends it over the network while Steam
  Link is running. You can add other programs (Moonlight, etc.) or have it send all the time.
- A **receiver on SteamOS** turns that into an input device called "&lt;your PC&gt; Mic". It
  shows up in Steam's *Settings → Audio* and in games, and goes away about a minute after
  you stop streaming.
- Optional **noise suppression** ([RNNoise](https://github.com/xiph/rnnoise)), toggled from
  the tray. It runs on the Steam Machine and works really well against fan hum and
  keyboard noise.
- You can follow the Windows default mic or pick a specific one, and there's a mute hotkey
  (<kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>M</kbd>).
- The SteamOS side installs entirely in your home folder (a Flatpak plus a user service), so it
  doesn't touch the read-only system and doesn't need `sudo`.

## Setup

You need a Windows 10/11 PC and a SteamOS device (or another Linux box with PipeWire and
Flatpak) on the same network.[^away]

[^away]: If you want it to work away from home, put both devices on a VPN. I use
    [Tailscale](https://tailscale.com) and just enter the Steam Machine's Tailscale name as
    the receiver.

**1. Steam Deck / Steam Machine:** switch to Desktop Mode, open Konsole and run:

```bash
curl -fsSL https://github.com/hoenchioma/miclink/releases/latest/download/install-receiver.sh | bash
```

It installs the receiver, sets it up to run in the background (Game Mode too), and prints
the addresses you can use to reach it, e.g. `steamdeck.local` or `192.168.1.50`. (If you'd
rather look first, grab `install-receiver.sh` and `miclink-receiver.flatpak` from the
[releases page](https://github.com/hoenchioma/miclink/releases/latest) and run
`bash install-receiver.sh ./miclink-receiver.flatpak`.)

**2. Windows:** download and run `MicLink-Setup.exe` from the
[releases page](https://github.com/hoenchioma/miclink/releases/latest). It installs for your
user only. It isn't code-signed, so SmartScreen will complain: *More info → Run anyway*.
On first start it opens Settings. Put one of the addresses from step 1 in **Receivers**
and save. There's also a portable `MicLink.exe` if you don't want to install anything.

**3. Use it:** open Steam Link and connect. The tray icon goes green, and on the Steam
Machine **Settings → Audio** now shows your PC's mic.

## Using the tray app

Icon colours: **grey** = off, **blue outline** = waiting for Steam Link, **green** =
sending, **red** = muted, **orange** = something's wrong (hover over it to see what).

Right-click for the menu: mute, which mic to use, noise suppression on/off, when to send,
start with Windows. Left-click opens Settings (display name, receiver address, trigger
programs, and a mic level meter so you can check it's hearing you).

**More than one SteamOS device?** List them all in **Receivers**, separated by commas
(e.g. `steammachine.local, steamdeck.local`), then pick the one you're streaming from
under **Send to** in the right-click menu. MicLink only sends to that one and remembers
your choice.

Settings are stored in `%APPDATA%\MicLink\config.ini`, and there's a small log next to it.

## Things I've run into

- **Use headphones.** If the game sound plays through your PC speakers, the mic picks it
  up and your friends hear an echo.
- **Connect first, then launch the game.** Some games only look for mics when they start.
  The mic shows up on the Steam Machine within a second of Steam Link connecting.
- **`.local` name not working?** Use the IP address instead (Steam Machine: *Settings →
  Internet*).
- **Checking the receiver:** `journalctl --user -f _COMM=python3` on the Steam Machine shows
  connections, and `python3 tools/test-sender.py <address>` sends a test tone without a mic.
- **Who can send to it:** the receiver only accepts audio from private network addresses
  (home network, VPN), never the internet. To lock it down further, e.g. to Tailscale only:

  ```bash
  flatpak override --user --env=MICLINK_IFACE=tailscale0 --env=MICLINK_ALLOW=100.64.0.0/10 io.github.hoenchioma.MicLink
  systemctl --user restart miclink-receiver
  ```

  Other receiver settings: `MICLINK_PORT` (default 47800), `MICLINK_GRACE` (seconds to keep
  the mic after the PC stops, default 60), `MICLINK_VAD_THRESHOLD` / `MICLINK_VAD_GRACE`
  (noise suppression's voice threshold %, default 60, and hold time in ms, default 200).

## Uninstalling

- **Windows:** *Settings → Apps → Installed apps → MicLink → Uninstall*.
- **SteamOS:** `curl -fsSL https://github.com/hoenchioma/miclink/releases/latest/download/install-receiver.sh | bash -s -- --uninstall`

## How it works

The tray app captures the mic with WASAPI (Windows converts it to 48 kHz mono 16-bit) and
sends 10 ms chunks over UDP to port 47800. It only opens the mic while a trigger program
is running, so Windows' "mic in use" indicator shows when it's live.

The receiver is a Python script in a Flatpak. It keeps a small jitter buffer and pipes the
audio into `pw-cat`, which shows up in PipeWire as an `Audio/Source`, i.e. a microphone. Noise
suppression uses the RNNoise LADSPA plugin from
[werman/noise-suppression-for-voice](https://github.com/werman/noise-suppression-for-voice).
It's switched by a flag bit in each packet's header, so the toggle on the PC takes effect
straight away.

Packets have a 16-byte header (`"MLNK"`, version, type: audio/hello/bye, flags, session id,
sequence number), followed by 480 samples of audio or, for "hello", the PC's display name.

## Building it yourself

- **Windows:** `powershell -ExecutionPolicy Bypass -File windows\build.ps1`. It uses the C#
  compiler that ships with Windows, so no Visual Studio needed.
- **Receiver:** `bash receiver/build.sh` on any Linux with Flatpak. It downloads the
  RNNoise plugin and checks its hash. Install the result with `bash install-receiver.sh receiver/dist/miclink-receiver.flatpak`.

## Credits & license

Noise suppression is [RNNoise](https://github.com/xiph/rnnoise) (Xiph.Org) via
[werman/noise-suppression-for-voice](https://github.com/werman/noise-suppression-for-voice).
MicLink is GPL-3.0, see [LICENSE](LICENSE). Not affiliated with Valve or Steam.
