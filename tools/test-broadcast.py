"""Checks that BACnet/IP discovery works on this system. Run by the build on Linux and macOS.

Usage: python3 tools/test-broadcast.py <path to bacnet-cli>

Linux and macOS only deliver broadcasts to sockets that are not tied to one adapter's address, unlike
Windows. This plays two devices that answer Who-Is, one by broadcast and one straight to the sender.
"""
import re
import shutil
import socket
import subprocess
import sys
import threading

PORT = 47808
command = ["ip", "-4", "addr"] if shutil.which("ip") else ["ifconfig"]
listing = subprocess.run(command, capture_output=True, text=True, check=True).stdout
ip, broadcast = next(m.groups() for m in re.finditer(r"inet (?!127\.)([\d.]+).*?(?:brd|broadcast) ([\d.]+)", listing))
print(f"Using {ip}, broadcast address {broadcast}")


def i_am(instance: int, function: int) -> bytes:
    apdu = bytes([0x10, 0, 0xC4]) + (8 << 22 | instance).to_bytes(4, "big") + bytes([0x22, 5, 0xC4, 0x91, 3, 0x21, 15])
    return bytes([0x81, function]) + (6 + len(apdu)).to_bytes(2, "big") + bytes([1, 0]) + apdu


listener = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEPORT, 1)
listener.bind(("", PORT))
sender = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
sender.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
sender.bind((ip, 0))


def answer() -> None:
    while True:
        data, source = listener.recvfrom(1500)
        if data[:2] == b"\x81\x0b" and data[-2:] == b"\x10\x08":  # a broadcast Who-Is for every device
            print(f"Who-Is from {source[0]}:{source[1]}", flush=True)
            sender.sendto(i_am(4321, 0x0B), (broadcast, PORT))
            sender.sendto(i_am(4322, 0x0A), source)


threading.Thread(target=answer, daemon=True).start()
result = subprocess.run([sys.argv[1], "--interface", ip, "devices"], capture_output=True, text=True, timeout=60)
print(result.stdout, result.stderr)
missing = [what for instance, what in ((4321, "broadcast"), (4322, "direct")) if f"Device {instance}" not in result.stdout]
if missing:
    print(f"::error::The {' and '.join(missing)} reply was not received")
    sys.exit(1)
print("Broadcast and direct replies were both received")
