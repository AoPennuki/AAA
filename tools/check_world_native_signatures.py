from pathlib import Path
import re
import struct
import sys

import pefile


def check(image, signatures):
    pe = pefile.PE(str(image), fast_load=True)
    section = next(s for s in pe.sections if s.Name.startswith(b".text"))
    raw = section.get_data()
    for name, signature in signatures:
        terms = signature.split()
        pattern = b"".join(b"." if "?" in term else re.escape(bytes.fromhex(term)) for term in terms)
        matches = list(re.finditer(pattern, raw, re.S))
        if len(matches) != 1:
            raise RuntimeError(f"{image.name} {name} matched {len(matches)} places")
        start = matches[0].start()
        target = start + 5 + struct.unpack_from("<i", raw, start + 1)[0] if terms[0] == "E8" else start
        if not 0 <= target < len(raw):
            raise RuntimeError(f"{image.name} {name} target outside .text")
        print(f"PASS {name} .text+0x{target:X}")


if __name__ == "__main__":
    if len(sys.argv) == 1:
        raise SystemExit("Pass one or more installed ffxiv_dx11.exe paths. Requires pefile.")
    source = Path(__file__).resolve().parents[1] / "src/source"
    paths = list((source / "Brio.Upstream/WorldObjects").glob("*Service.cs"))
    paths.append(source / "TimelineRecorder.Game/BrioActorBoneDriver.cs")
    expression = re.compile(
        r'(?:NativeSignature\.Resolve\(scanner,\s*|UpdateBonePhysicsSignature\s*=\s*)"([0-9A-F ?]+)"'
    )
    signatures = [
        (f"{path.stem}.{index}", match.group(1))
        for path in sorted(paths)
        for index, match in enumerate(expression.finditer(path.read_text(encoding="utf-8-sig")), start=1)
    ]
    if len(signatures) != 11:
        raise RuntimeError(f"Expected eleven world placement, VFX and bone-updater signatures, found {len(signatures)}")
    for file in map(Path, sys.argv[1:]):
        print(file)
        check(file, signatures)
