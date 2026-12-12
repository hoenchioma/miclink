# MicLink

**Use your PC's microphone on a Steam Deck or Steam Machine while you stream from it with Steam Link.**

When a SteamOS device is the *host* of a Steam Remote Play / Steam Link session, Steam
streams its video and sound to your PC, but your PC's microphone never makes it back:
SteamOS doesn't create a "Steam Streaming Microphone" like Windows hosts do, so games
and voice chat on the Deck see **"No input devices detected"**.

MicLink adds that missing piece. A small tray app on Windows sends your mic over
your network, and a background service on the SteamOS device turns it into a normal input device called **"&lt;your PC&gt; Mic"** that Steam, games and
voice chat can use.

```
 Windows PC                                         Steam Deck / Steam Machine
┌──────────────────────────┐   home network or     ┌────────────────────────────────┐
│ mic ──► MicLink tray app │ ── VPN, UDP 47800 ──► │ MicLink receiver (Flatpak)     │
│        (starts with      │   48 kHz mono, 10 ms  │  └─► RNNoise (optional)        │
│         Steam Link)      │                       │      └─► "<PC name> Mic" input │
└──────────────────────────┘                       └────────────────────────────────┘
```

## Features

- **Just works with Steam Link** – sends only while a trigger program is running
  (`SteamLink.exe` by default; add Moonlight or anything else, or send always).
- **Shows up as a real mic** on SteamOS, named after your PC, in Steam's
  *Settings → Audio* and in every game. It appears when your PC connects and disappears
  60 s after it stops (so a quick reconnect doesn't pull it out from under a game).
- **Noise suppression** with [RNNoise](https://github.com/xiph/rnnoise), switched on/off
  from the tray. In testing it removed fan hum, broadband noise and keyboard clicks
  completely between words (−38 dB → silent) while keeping the voice level within 1 dB.
- **Mic choice** – follow the Windows default mic, or pick one; if your pick is
  unplugged it falls back to the default and switches back when it returns.
- **Low latency** – roughly 50–70 ms mouth-to-game on a home network.
- **Mute hotkey** – <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>M</kbd>, with a short beep.
- **Leaves SteamOS alone** – everything installs into your home folder as a Flatpak plus a
  user service. No `sudo`, no read-only-filesystem changes, survives SteamOS updates.
- **Stays private** – the receiver only accepts audio from private network addresses
  (your home network, or a VPN such as Tailscale), never from the open internet, and can
  be locked down to a single network or interface.

## Requirements

- **Windows 10/11** PC (uses the .NET Framework 4.8 that ships with Windows).
- **SteamOS 3** device (Steam Deck, Steam Machine) – or any Linux desktop with PipeWire and Flatpak.
- Both on the **same network** (e.g. your home Wi-Fi/Ethernet), or connected through a VPN.[^away]

[^away]: To use MicLink away from home, the easiest option is [Tailscale](https://tailscale.com):
    install it on both devices, then use the Deck's Tailscale name or `100.x.y.z` address as the
    receiver. Any VPN that puts both devices on a private network works the same way.

## Install

### 1. On the Steam Deck / Steam Machine

Switch to **Desktop Mode**, open **Konsole**, and run:

```bash
curl -fsSL https://github.com/hoenchioma/miclink/releases/latest/download/install-receiver.sh | bash
```

This installs the receiver Flatpak (and, if needed, its runtime from Flathub) for your
user only, sets it up as a background service that also runs in Game Mode, and prints the
addresses you can use on your PC (e.g. `steamdeck.local` or `192.168.1.50`). You can go
back to Game Mode afterwards.

<details>
<summary>Prefer to download first?</summary>

Download `install-receiver.sh` and `miclink-receiver.flatpak` from the
[latest release](https://github.com/hoenchioma/miclink/releases/latest), then:

```bash
bash install-receiver.sh ./miclink-receiver.flatpak
```
</details>

### 2. On the Windows PC

1. Download **`MicLink-Setup.exe`** from the [latest release](https://github.com/hoenchioma/miclink/releases/latest) and run it.
   No admin rights are needed. Windows SmartScreen may warn because the app isn't
   code-signed: click **More info → Run anyway**.
2. On first start MicLink opens **Settings**. Set **Receiver** to one of the addresses the
   Deck's installer printed – its name with `.local` (e.g. `steamdeck.local`) or its IP
   address (e.g. `192.168.1.50`; on the Deck: *Settings → Internet* shows it). Click **Save**.
   The microphone icon lives in the system tray (it may be under the **^** arrow).

A portable `MicLink.exe` is also attached to each release if you'd rather not install.

### 3. Try it

Open Steam Link and connect to your Deck. The tray icon turns green, and on the Deck
**Settings → Audio** now lists **"&lt;your PC&gt; Mic"** as the input with a moving level
meter. Talk – games and Steam voice chat hear you.

## Using the tray app

| Icon | Meaning |
|---|---|
| ⚪ grey, crossed out | Off (disabled from the menu) |
| 🔵 blue outline | Waiting for a trigger program (e.g. Steam Link) to start |
| 🟢 green | Sending your mic |
| 🔴 red, crossed out | Muted (<kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>M</kbd>) |
| 🟠 orange | Problem – hover for details (no mic found, receiver name can't be resolved, …) |

**Right-click menu:** status line · Enabled · Mute · **Microphone** (Follow Windows default,
or pick one) · **Noise suppression (RNNoise)** · Send (only while trigger programs run / always) ·
Settings… · Start with Windows · About · Exit.

**Settings (left-click):**

- **Display name** – shown on the receiver as "&lt;name&gt; Mic". Empty = your PC's name.
- **Receiver** – IP address or name of the Deck / Steam Machine (`192.168.1.50`, `steamdeck.local`, a Tailscale name, …).
- **Microphone** – same choice as the menu.
- **Trigger programs** – one per line (e.g. `SteamLink.exe`, `Moonlight.exe`); use the
  drop-down + **Add** to pick from running programs.
- **Start with Windows**, **Noise suppression**, and a live **mic level** meter.

Settings live in `%APPDATA%\MicLink\config.ini`; a short status log is in
`%APPDATA%\MicLink\miclink.log`.

## Noise suppression

Noise suppression runs **on the receiver** using the RNNoise LADSPA plugin from
[werman/noise-suppression-for-voice](https://github.com/werman/noise-suppression-for-voice).
The tray toggle sets a bit in every packet's header (the packets don't get any bigger), so
the receiver always applies your current choice within 10 ms. It uses about 5 % of one CPU
core on a Steam Machine and adds ~10 ms of latency.

RNNoise also gates the mic when you're not speaking (voice-activity threshold 60 %,
200 ms grace). Both can be tuned on the receiver:

```bash
flatpak override --user --env=MICLINK_VAD_THRESHOLD=80 --env=MICLINK_VAD_GRACE=300 io.github.hoenchioma.MicLink
systemctl --user restart miclink-receiver
```

## Tips & troubleshooting

- **Use headphones.** If the game's sound comes out of your PC speakers, your mic hears it
  and your friends get an echo.
- **A game doesn't see the mic?** Some games only look for microphones when they start.
  Connect Steam Link first (the mic appears within a second), *then* launch the game.
- **No device on the Deck?** Check the tray icon is green (orange means it can't find the
  receiver – hover for details) and that both devices are on the same network. If
  `steamdeck.local` doesn't resolve, use the IP address instead. On the Deck: `journalctl --user -f _COMM=python3` shows connections, and
  `systemctl --user status miclink-receiver` shows the service.
- **Test without a mic:** `python3 tools/test-sender.py <receiver>` plays a tone through
  the receiver.
- **Lock it down:** by default anyone on your private network could send audio to the
  receiver. To accept only your Tailscale devices, or only one subnet:
  `flatpak override --user --env=MICLINK_IFACE=tailscale0 --env=MICLINK_ALLOW=100.64.0.0/10 io.github.hoenchioma.MicLink`
  (or e.g. `--env=MICLINK_ALLOW=192.168.1.0/24`), then `systemctl --user restart miclink-receiver`.

| Receiver setting (env var) | Default | |
|---|---|---|
| `MICLINK_PORT` | `47800` | UDP port |
| `MICLINK_IFACE` | *(all)* | Only listen on this interface (e.g. `tailscale0`, `wlan0`) |
| `MICLINK_ALLOW` | private ranges¹ | Comma-separated sender networks to accept |
| `MICLINK_GRACE` | `60` | Seconds to keep the device after the sender stops |
| `MICLINK_VAD_THRESHOLD` | `60` | RNNoise voice threshold (%) |
| `MICLINK_VAD_GRACE` | `200` | RNNoise voice grace period (ms) |

¹ `10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 169.254.0.0/16, 100.64.0.0/10` (Tailscale/CGNAT), `127.0.0.0/8`.

## Uninstall

- **Windows:** *Settings → Apps → Installed apps → MicLink → Uninstall* (asks whether to keep your settings).
- **Steam Deck / Steam Machine:**
  ```bash
  curl -fsSL https://github.com/hoenchioma/miclink/releases/latest/download/install-receiver.sh | bash -s -- --uninstall
  ```

## How it works

- The tray app captures the mic with WASAPI in shared mode, letting Windows convert it to
  48 kHz mono 16-bit, and sends 10 ms frames over UDP. It only opens the mic while a
  trigger program runs, so Windows' "mic in use" indicator tells you when it's live.
- The receiver keeps a small jitter buffer (30 ms, self-correcting for clock drift) and
  feeds a `pw-cat` stream whose `media.class` is `Audio/Source`, which PipeWire presents
  as a microphone. One device per sending PC.

**Wire format** (UDP, little-endian): a 16-byte header – `"MLNK"`, version `1`, type
(`1` audio, `2` hello, `3` bye), flags (bit 0 = noise suppression), 32-bit session id,
32-bit sequence number – then for *audio* 960 bytes of PCM (480 samples), for *hello*
the UTF-8 display name (≤ 64 bytes, sent first and once a second).

## Building from source

**Windows** – no SDK needed:

```powershell
powershell -ExecutionPolicy Bypass -File windows\build.ps1   # -> windows\dist\MicLink.exe, MicLink-Setup.exe
```

**Receiver** – on any Linux with Flatpak (no SDK or flatpak-builder needed):

```bash
bash receiver/build.sh                                       # -> receiver/dist/miclink-receiver.flatpak
bash install-receiver.sh receiver/dist/miclink-receiver.flatpak
```

`build.sh` downloads the RNNoise plugin from its upstream release and verifies its SHA-256.

## Repository layout

```
windows/    tray app (App.cs, CoreAudio.cs, Streamer.cs), installer (Setup.cs), build.ps1
receiver/   miclink-receiver.py, build.sh (Flatpak bundle)
install-receiver.sh   installer / updater / uninstaller for the receiver
tools/      test-sender.py
```

## Credits & license

- [RNNoise](https://github.com/xiph/rnnoise) by Xiph.Org / Jean-Marc Valin, packaged as a
  plugin by [werman/noise-suppression-for-voice](https://github.com/werman/noise-suppression-for-voice) (GPL-3.0).
- MicLink is licensed under the [GNU GPL v3.0](LICENSE).

MicLink is not affiliated with Valve, Steam or Tailscale.
