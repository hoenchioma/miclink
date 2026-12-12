#!/usr/bin/env python3
"""MicLink receiver - https://github.com/hoenchioma/miclink (GPL-3.0)

Listens for microphone audio sent by the MicLink tray app (over the local
network, Tailscale or any VPN) and exposes each sender as a PipeWire input device named "<display name> Mic".
The device appears when a sender connects and is removed after a grace
period with no packets (default 60 s).

Wire format (UDP, little-endian), 16-byte header:
    magic   4s  b"MLNK"
    version B   1
    type    B   1 = AUDIO, 2 = HELLO, 3 = BYE
    flags   H   reserved
    session I   random per sender run
    seq     I   packet counter
  AUDIO payload: 10 ms of 48 kHz mono s16le (480 samples, 960 bytes)
  HELLO payload: UTF-8 display name (max 64 bytes)
  flags bit 0: sender wants noise suppression (RNNoise) applied here
"""

import array
import collections
import ctypes as C
import fcntl
import ipaddress
import os
import signal
import socket
import struct
import subprocess
import sys
import termios
import threading
import time

PORT = int(os.environ.get("MICLINK_PORT", "47800"))
GRACE_SECONDS = float(os.environ.get("MICLINK_GRACE", "60"))
# Default: listen on every interface, but only accept senders on private
# networks (home LAN ranges, link-local, Tailscale/CGNAT, loopback), never the
# open internet. MICLINK_IFACE=tailscale0 restricts it to a single interface.
IFACE = os.environ.get("MICLINK_IFACE", "").strip()
PRIVATE_NETS = ("10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,169.254.0.0/16,"
                "100.64.0.0/10,127.0.0.0/8")
ALLOWED_NETS = [ipaddress.ip_network(n.strip()) for n in
                os.environ.get("MICLINK_ALLOW", PRIVATE_NETS).split(",") if n.strip()]

MAGIC = b"MLNK"
HEADER = struct.Struct("<4sBBHII")
T_AUDIO, T_HELLO, T_BYE = 1, 2, 3
RATE = 48000
FRAME_SAMPLES = 480                 # 10 ms
FRAME_BYTES = FRAME_SAMPLES * 2
SILENCE = bytes(FRAME_BYTES)

PREBUFFER_FRAMES = 3                # wait for 30 ms of audio before playing
MAX_JITTER_FRAMES = 10              # above 100 ms queued, drop back to PREBUFFER
PIPE_TARGET_BYTES = FRAME_BYTES * 2  # keep ~20 ms inside the pw-cat pipe


F_DENOISE = 0x1
RNNOISE_LIB = os.environ.get("MICLINK_RNNOISE", "/app/lib/miclink/librnnoise_ladspa.so")
VAD_THRESHOLD = float(os.environ.get("MICLINK_VAD_THRESHOLD", "60"))   # % voice probability
VAD_GRACE_MS = float(os.environ.get("MICLINK_VAD_GRACE", "200"))


class _LadspaDescriptor(C.Structure):
    pass


_LadspaDescriptor._fields_ = [
    ("UniqueID", C.c_ulong), ("Label", C.c_char_p), ("Properties", C.c_int),
    ("Name", C.c_char_p), ("Maker", C.c_char_p), ("Copyright", C.c_char_p),
    ("PortCount", C.c_ulong), ("PortDescriptors", C.POINTER(C.c_int)),
    ("PortNames", C.POINTER(C.c_char_p)), ("PortRangeHints", C.c_void_p),
    ("ImplementationData", C.c_void_p),
    ("instantiate", C.CFUNCTYPE(C.c_void_p, C.POINTER(_LadspaDescriptor), C.c_ulong)),
    ("connect_port", C.CFUNCTYPE(None, C.c_void_p, C.c_ulong, C.POINTER(C.c_float))),
    ("activate", C.CFUNCTYPE(None, C.c_void_p)),
    ("run", C.CFUNCTYPE(None, C.c_void_p, C.c_ulong)),
    ("run_adding", C.c_void_p), ("set_run_adding_gain", C.c_void_p),
    ("deactivate", C.CFUNCTYPE(None, C.c_void_p)),
    ("cleanup", C.CFUNCTYPE(None, C.c_void_p)),
]
_rnnoise_desc = None


def _load_rnnoise():
    global _rnnoise_desc
    if _rnnoise_desc is None:
        lib = C.CDLL(RNNOISE_LIB)
        lib.ladspa_descriptor.restype = C.POINTER(_LadspaDescriptor)
        lib.ladspa_descriptor.argtypes = [C.c_ulong]
        i = 0
        while True:
            d = lib.ladspa_descriptor(i)
            if not d:
                raise RuntimeError("noise_suppressor_mono not found in " + RNNOISE_LIB)
            if d.contents.Label == b"noise_suppressor_mono":
                _rnnoise_desc = (lib, d)
                break
            i += 1
    return _rnnoise_desc


class Denoiser:
    """RNNoise (werman LADSPA plugin) on 10 ms s16 frames."""

    def __init__(self):
        self.lib, self.dp = _load_rnnoise()
        d = self.dp.contents
        self.h = d.instantiate(self.dp, RATE)
        if not self.h:
            raise RuntimeError("RNNoise instantiate failed")
        self.inp = (C.c_float * FRAME_SAMPLES)()
        self.out = (C.c_float * FRAME_SAMPLES)()
        self.ctrl = {}
        values = {"VAD Threshold (%)": VAD_THRESHOLD, "VAD Grace Period (ms)": VAD_GRACE_MS,
                  "Retroactive VAD Grace (ms)": 0.0, "Placeholder": 0.0, "Dry Mix": 0.0}
        for p in range(d.PortCount):
            name = d.PortNames[p].decode()
            desc = d.PortDescriptors[p]
            if desc & 8:   # audio port
                d.connect_port(self.h, p, C.cast(self.inp if desc & 1 else self.out, C.POINTER(C.c_float)))
            else:          # control port
                self.ctrl[p] = C.c_float(values.get(name, 0.0))
                d.connect_port(self.h, p, C.pointer(self.ctrl[p]))
        d.activate(self.h)

    def process(self, pcm):
        samples = array.array("h", pcm)
        inp = self.inp
        for i, v in enumerate(samples):
            inp[i] = v / 32768.0
        self.dp.contents.run(self.h, FRAME_SAMPLES)
        out = array.array("h", bytes(FRAME_BYTES))
        for i, v in enumerate(self.out):
            x = int(v * 32768.0)
            out[i] = 32767 if x > 32767 else (-32768 if x < -32768 else x)
        return out.tobytes()

    def close(self):
        d = self.dp.contents
        try:
            d.deactivate(self.h)
            d.cleanup(self.h)
        except Exception:
            pass


def log(msg):
    print(time.strftime("%H:%M:%S"), msg, flush=True)


def iface_ipv4(name):
    """Return the IPv4 address of an interface, or None."""
    SIOCGIFADDR = 0x8915
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        packed = fcntl.ioctl(s.fileno(), SIOCGIFADDR,
                             struct.pack("256s", name.encode()[:15]))
        return socket.inet_ntoa(packed[20:24])
    except OSError:
        return None
    finally:
        s.close()


def clean_name(raw):
    name = raw.decode("utf-8", "replace").strip()
    name = "".join(ch for ch in name if ch.isprintable() and ch not in '"\\{}')
    return (name[:64] or "Remote")


class Sender:
    """One remote laptop: a jitter buffer feeding a pw-cat virtual source."""

    def __init__(self, ip, name):
        self.ip = ip
        self.name = name
        self.want_name = name
        self.session = None
        self.last_packet = time.monotonic()
        self.queue = collections.deque()
        self.playing = False
        self.lock = threading.Lock()
        self.proc = None
        self.stop = threading.Event()
        self.stats = collections.Counter()
        self.denoiser = None
        self.denoise_on = False
        self._start_pwcat()
        self.thread = threading.Thread(target=self._writer, daemon=True)
        self.thread.start()

    def _start_pwcat(self):
        # Steam lists virtual devices by node.name, so the friendly name goes there too.
        label = f"{self.name} Mic"
        props = ('{ media.class = "Audio/Source" '
                 f'node.name = "{label}" '
                 f'node.description = "{label}" '
                 f'node.nick = "{label}" '
                 f'media.name = "{label}" '
                 f'miclink.sender = "{self.ip}" '
                 'media.role = "Communication" '
                 'node.virtual = false }')
        cmd = ["pw-cat", "--playback", "--raw", "--format", "s16",
               "--rate", str(RATE), "--channels", "1",
               "--latency", "10ms", "-P", props, "-"]
        self.proc = subprocess.Popen(cmd, stdin=subprocess.PIPE,
                                     stdout=subprocess.DEVNULL)
        log(f"device added: '{self.name} Mic' for {self.ip}")

    def pipe_bytes(self):
        try:
            buf = fcntl.ioctl(self.proc.stdin.fileno(), termios.FIONREAD,
                              b"\0\0\0\0")
            return struct.unpack("i", buf)[0]
        except OSError:
            return 0

    def push(self, pcm, denoise=False):
        if denoise != self.denoise_on:
            self.denoise_on = denoise
            log(f"{self.ip}: noise suppression {'ON' if denoise else 'off'}")
            if denoise and self.denoiser is None:
                try:
                    self.denoiser = Denoiser()
                except Exception as e:
                    log(f"RNNoise unavailable, passing audio through: {e}")
        if denoise and self.denoiser is not None:
            pcm = self.denoiser.process(pcm)
        with self.lock:
            self.queue.append(pcm)
            if len(self.queue) > MAX_JITTER_FRAMES:
                self.stats["dropped"] += len(self.queue) - PREBUFFER_FRAMES
                while len(self.queue) > PREBUFFER_FRAMES:
                    self.queue.popleft()

    def _next_frame(self):
        with self.lock:
            if not self.playing:
                if len(self.queue) >= PREBUFFER_FRAMES:
                    self.playing = True
                else:
                    return SILENCE
            if self.queue:
                return self.queue.popleft()
            self.playing = False          # underrun: rebuffer
            self.stats["underruns"] += 1
            return SILENCE

    def _writer(self):
        out = self.proc.stdin
        while not self.stop.is_set():
            if self.want_name != self.name:          # rename requested: recreate the node
                log(f"rename {self.ip}: '{self.name}' -> '{self.want_name}'")
                self._kill()
                self.name = self.want_name
                self._start_pwcat()
                out = self.proc.stdin
                continue
            if self.proc.poll() is not None:
                log(f"pw-cat for {self.ip} exited ({self.proc.returncode}); restarting")
                time.sleep(1)
                self._start_pwcat()
                out = self.proc.stdin
                continue
            try:
                while self.pipe_bytes() < PIPE_TARGET_BYTES:
                    out.write(self._next_frame())
                    out.flush()
            except (BrokenPipeError, ValueError):
                continue
            time.sleep(0.002)

    def rename(self, name):
        self.want_name = name   # applied by the writer thread, which owns pw-cat

    def _kill(self):
        try:
            self.proc.stdin.close()
        except OSError:
            pass
        try:
            self.proc.terminate()
            self.proc.wait(timeout=2)
        except Exception:
            self.proc.kill()

    def close(self):
        self.stop.set()
        self.thread.join(timeout=1)
        self._kill()
        if self.denoiser is not None:
            self.denoiser.close()
        log(f"device removed: '{self.name} Mic' ({self.ip}) "
            f"underruns={self.stats['underruns']} dropped={self.stats['dropped']}")


def main():
    senders = {}
    sock = None
    bound_ip = None

    def shutdown(*_):
        for s in list(senders.values()):
            s.close()
        sys.exit(0)

    signal.signal(signal.SIGTERM, shutdown)
    signal.signal(signal.SIGINT, shutdown)
    log(f"MicLink receiver starting (port {PORT}, interface {IFACE or 'all'}, "
        f"accepting {', '.join(str(n) for n in ALLOWED_NETS)}, grace {GRACE_SECONDS:.0f}s)")

    while True:
        # Bind to all interfaces, or (re)bind to one interface's address if
        # MICLINK_IFACE is set (e.g. tailscale0), following address changes.
        ip = iface_ipv4(IFACE) if IFACE else "0.0.0.0"
        if ip != bound_ip:
            if sock:
                sock.close()
                sock = None
            if ip:
                sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1 << 18)
                sock.bind((ip, PORT))
                sock.settimeout(1.0)
                log(f"listening on {ip}:{PORT}")
            else:
                log(f"waiting for interface {IFACE}")
            bound_ip = ip
        if not sock:
            time.sleep(5)
            continue

        try:
            data, (src, _port) = sock.recvfrom(2048)
        except socket.timeout:
            data = None
        except OSError:
            bound_ip = None
            continue

        now = time.monotonic()
        if data and len(data) >= HEADER.size:
            magic, ver, ptype, flags, session, _seq = HEADER.unpack_from(data)
            addr = ipaddress.ip_address(src)
            if magic == MAGIC and ver == 1 and any(addr in n for n in ALLOWED_NETS):
                payload = data[HEADER.size:]
                s = senders.get(src)
                if ptype == T_HELLO:
                    name = clean_name(payload)
                    if s is None:
                        s = senders[src] = Sender(src, name)
                    else:
                        s.rename(name)
                elif ptype == T_AUDIO and len(payload) == FRAME_BYTES:
                    if s is None:
                        continue        # wait for HELLO (sent first, then every second)
                    s.push(payload, bool(flags & F_DENOISE))
                elif ptype == T_BYE and s is not None:
                    log(f"{src} said bye; keeping device for {GRACE_SECONDS:.0f}s")
                if s is not None:
                    if s.session != session:
                        if s.session is not None:
                            log(f"{src} restarted (new session)")
                        s.session = session
                    s.last_packet = now

        for ip_, s in list(senders.items()):
            if now - s.last_packet > GRACE_SECONDS:
                s.close()
                del senders[ip_]


if __name__ == "__main__":
    main()
