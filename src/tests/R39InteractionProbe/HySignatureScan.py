"""Offline signature check for the HY scene-isolation hooks on a CN client image.

Reports whether the zone-send entry, the zone-heartbeat site, the direct-message
permission entry and the object-interaction entry resolve, and which heartbeat opcode
the image actually uses. Run it against the client's ffxiv_dx11.exe.
"""
from __future__ import annotations

import struct
import sys
from pathlib import Path

SIGNATURES = {
    "send": "48 89 5C 24 ?? 48 89 74 24 ?? 4C 89 64 24 ?? 55 41 56 41 57 48 8B EC 48 83 EC 70",
    "heartbeat": "C7 44 24 ?? ?? ?? ?? ?? 48 F7 F1",
    "direct-message": "48 89 5C 24 ?? 57 48 83 EC 20 48 63 FA 41 0F B6 D8",
    "interaction": "48 89 5C 24 ?? 48 89 6C 24 ?? 56 48 83 EC 20 48 8B E9 41 0F B6 F0",
}
PROFILES = {0x368: "CN 7.58 (872)", 0x086: "CN 7.59 (134)"}


def compile_pattern(text: str):
    values, mask = bytearray(), bytearray()
    for token in text.split():
        if token == "??":
            mask.append(0)
            values.append(0)
        else:
            mask.append(1)
            values.append(int(token, 16))
    return bytes(values), bytes(mask)


def scan(image: bytes, pattern: str) -> list[int]:
    values, mask = compile_pattern(pattern)
    size = len(values)
    hits, index = [], 0
    while True:
        index = image.find(values[:1], index)
        if index < 0:
            break
        window = image[index:index + size]
        if len(window) == size and all(not mask[i] or window[i] == values[i] for i in range(size)):
            hits.append(index)
        index += 1
    return hits


def main() -> int:
    path = Path(sys.argv[1])
    image = path.read_bytes()
    print("image", path.name, len(image), "bytes")

    results = {name: scan(image, pattern) for name, pattern in SIGNATURES.items()}
    for name, hits in results.items():
        print(f"{name} signature hits {len(hits)}", [hex(x) for x in hits[:4]])

    opcodes = sorted({struct.unpack_from("<I", image, at + 4)[0] for at in results["heartbeat"]})
    print("heartbeat immediate values", [hex(x) for x in opcodes])
    for opcode in opcodes:
        print(f"MATCH opcode {opcode:#06x} -> {PROFILES.get(opcode, 'unknown build')}")

    missing = [name for name, hits in results.items() if not hits]
    print("MISSING", missing if missing else "none")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
