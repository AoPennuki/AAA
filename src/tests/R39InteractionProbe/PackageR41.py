"""Package the R41 HY scene-isolation QA clients and source archive."""
from __future__ import annotations

import hashlib
import json
import os
import shutil
import zipfile
from pathlib import Path

REPO = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa")
BUILD = REPO / "validation" / "r41-package"
OUT = Path(r"D:\CODEX\2026-08-13\l-ff14\work\aaa-r41-hy-scene-isolation")
DLL_SHA = "6212D0E4786B5FAFAA16881634907DB969EAD7F64513D2D4B2BA635F34D0780A"
IGNORED = {"bin", "obj", ".git", ".vs", ".idea", "__pycache__", "validation", "testresults"}
SKIP_SUFFIX = {".pdb", ".user", ".pyc", ".partial"}


def sha(path: Path) -> str:
    with path.open("rb") as handle:
        return hashlib.file_digest(handle, "sha256").hexdigest().upper()


def runtime_files(folder: Path):
    for directory, dirs, names in os.walk(folder):
        dirs[:] = sorted(dirs)
        for name in sorted(names):
            path = Path(directory, name)
            if path.is_file() and path.suffix.lower() not in SKIP_SUFFIX:
                yield path.relative_to(folder), path


def build_client_zip(edition: str, sdk: str) -> Path:
    staging = OUT / f"staging-{edition}"
    shutil.rmtree(staging, ignore_errors=True)
    staging.mkdir(parents=True)

    entries: dict[str, Path | bytes] = {}
    for relative, path in runtime_files(BUILD):
        entries[relative.as_posix()] = path

    qa = {
        "client": edition,
        "dalamudSdk": sdk,
        "dllSha256": DLL_SHA,
        "assemblyVersion": "3.0.6.4",
        "build": "PASS",
        "hySceneIsolation": "RESTORED",
        "offlineProbe": "PASS",
        "signatureScanCn758": "PASS",
        "retailOnlineHy": "NOT RUN",
        "retailPhotographyInGame": "NOT RUN",
        "detachedHyInGame": "NOT RUN",
        "fullRegression": "NOT RUN",
    }
    qa_bytes = json.dumps(qa, indent=2, ensure_ascii=False).encode()
    entries["QA.json"] = qa_bytes
    entries["QA.md"] = (REPO / "delivery" / "AAA_R41_HY_SCENE_ISOLATION.zh-CN.md").read_bytes()

    sums = "".join(
        f"{hashlib.sha256(p if isinstance(p, bytes) else p.read_bytes()).hexdigest().upper()}  {n}\n"
        for n, p in sorted(entries.items()))
    entries["SHA256SUMS.txt"] = sums.encode()

    archive = OUT / f"AAA-R41-HY-ISO-{edition}-QA.zip"
    archive.unlink(missing_ok=True)
    with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as z:
        for name, payload in sorted(entries.items()):
            if isinstance(payload, bytes):
                z.writestr(name, payload)
            else:
                z.write(payload, name)
    shutil.rmtree(staging, ignore_errors=True)
    print(f"{archive.name}: {len(entries)} entries, sha256={sha(archive)}")
    return archive


def build_source_zip() -> Path:
    archive = OUT / "AAA-R41-HY-ISO-SOURCE.zip"
    archive.unlink(missing_ok=True)
    include = ["src", "delivery", "tools", "runtime-input", "build-r40.ps1", "BUILD.md",
               "LICENSE", "README.md", "relay-endpoint.txt", ".gitignore"]
    count = 0
    with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as z:
        for name in include:
            source = REPO / name
            if not source.exists():
                continue
            if source.is_file():
                z.write(source, name)
                count += 1
                continue
            for directory, dirs, names in os.walk(source):
                dirs[:] = sorted(d for d in dirs if d.lower() not in IGNORED)
                for file in sorted(names):
                    path = Path(directory, file)
                    if path.is_file() and path.suffix.lower() not in SKIP_SUFFIX:
                        z.write(path, path.relative_to(REPO).as_posix())
                        count += 1
    print(f"{archive.name}: {count} entries, sha256={sha(archive)}")
    return archive


def main() -> int:
    OUT.mkdir(parents=True, exist_ok=True)
    a = build_client_zip("CN758", "15.0.4.2")
    b = build_client_zip("CN759", "15.0.4.2")
    c = build_source_zip()
    notes = REPO / "delivery" / "AAA_R41_HY_SCENE_ISOLATION.zh-CN.md"
    shutil.copyfile(notes, OUT / "HY-ISO-QA.zh-CN.md")
    sums = "".join(f"{sha(p)}  {p.name}\n" for p in (a, b, c) if p.exists())
    (OUT / "SHA256SUMS.txt").write_text(sums, encoding="utf-8")
    print(sums)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

