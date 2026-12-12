#!/usr/bin/env python3
"""Send a test tone to a MicLink receiver, without a real microphone.

Usage:
    python3 test-sender.py HOST [--seconds 8] [--name "Test"] [--freq 440] [--denoise]

HOST is the receiver's Tailscale name or IP (e.g. steamdeck). While it runs, the
receiver should show an input device called "<name> Mic" playing a steady tone.
"""
import argparse
import math
import random
import socket
import struct
import time

HEADER = struct.Struct("<4sBBHII")
T_AUDIO, T_HELLO, T_BYE = 1, 2, 3


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("host")
    ap.add_argument("--port", type=int, default=47800)
    ap.add_argument("--seconds", type=float, default=8)
    ap.add_argument("--name", default="Test")
    ap.add_argument("--freq", type=float, default=440)
    ap.add_argument("--denoise", action="store_true", help="ask the receiver to apply noise suppression")
    a = ap.parse_args()

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    # getaddrinfo (not gethostbyname) so .local names resolve via mDNS on Windows too
    target = socket.getaddrinfo(a.host, a.port, socket.AF_INET, socket.SOCK_DGRAM)[0][4]
    session, seq = random.getrandbits(32), 0
    flags = 1 if a.denoise else 0

    def send(ptype, payload=b""):
        nonlocal seq
        sock.sendto(HEADER.pack(b"MLNK", 1, ptype, flags, session, seq) + payload, target)
        seq += 1

    send(T_HELLO, a.name.encode()[:64])
    phase, step = 0.0, 2 * math.pi * a.freq / 48000
    frames = int(a.seconds * 100)
    start = time.perf_counter()
    for i in range(frames):
        samples = []
        for _ in range(480):
            samples.append(int(8000 * math.sin(phase)))
            phase += step
        send(T_AUDIO, struct.pack("<480h", *samples))
        if i % 100 == 99:
            send(T_HELLO, a.name.encode()[:64])
        deadline = start + (i + 1) * 0.01
        while time.perf_counter() < deadline:
            time.sleep(0.0005)
    send(T_BYE)
    print(f"sent {frames} frames ({a.seconds:g} s) to {target[0]}:{a.port}")


if __name__ == "__main__":
    main()
