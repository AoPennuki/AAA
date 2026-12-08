"""Search the CN client image for the zone-heartbeat opcode push and its division site."""
from __future__ import annotations

import sys
from pathlib import Path

IMAGES = [
    (r"E:\ffxiv(2000340)\game\CN758-Studio\ffxiv_dx11.exe", "CN758-Studio"),
    (r"E:\ffxiv(2000340)\game\ffxiv_dx11.exe", "game"),
]
CANDS = {"0x368": bytes.fromhex("68030000"), "0x086": bytes.fromhex("86000000"),
         "0x6a9": bytes.fromhex("a9060000")}


def main() -> int:
    for path, label in IMAGES:
        image = Path(path).read_bytes()
        print(f"== {label} {len(image)} bytes ==")
        for name, imm in CANDS.items():
            hits = []
            for disp in range(256):
                needle = bytes.fromhex("C74424") + bytes([disp]) + imm + bytes.fromhex("48F7F1")
                index = image.find(needle)
                if index >= 0:
                    hits.append((index, disp))
            print(f"  mov dword [rsp+disp], {name} ; div rcx -> {[(hex(a), d) for a, d in hits[:4]]}")
        # any imm32 push of the opcode followed closely by a division, regardless of disp form
        for name, imm in CANDS.items():
            index = image.find(imm)
            count = 0
            where = []
            while index >= 0 and count < 6:
                window = image[index:index + 12]
                if b"\x48\xf7\xf1" in window:
                    where.append(hex(index))
                index = image.find(imm, index + 1)
                count += 1
            print(f"  raw {name} near div: {where}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
