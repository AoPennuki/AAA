"""Archive and verify the full client and relay builds from one Git commit."""

import argparse
from hashlib import sha256
from pathlib import Path
import json
import subprocess
from zipfile import ZipFile

from package import HOST_DLLS, files, sha, write_zip_checked


ROOT = Path(__file__).resolve().parents[1]


def checksums(entries):
    rows = []
    for name, entry in sorted(entries.items()):
        digest = sha256(entry).hexdigest().upper() if isinstance(entry, bytes) else sha(entry)
        rows.append(f"{digest}  {name}\n")
    return "".join(rows).encode()


def package_client(folder, archive, entry, expected, source_commit):
    manifest = json.loads((folder / f"{entry}.json").read_text(encoding="utf-8-sig"))
    for key in ("InternalName", "AssemblyVersion", "DalamudApiLevel", "EffectiveApiLevel", "ApplicableVersion"):
        if manifest[key] != expected[key]:
            raise ValueError(f"{folder.name} manifest differs on {key}")
    other_entry = "AAA" if entry == "TimelineRecorder" else "TimelineRecorder"
    if (folder / f"{other_entry}.dll").exists():
        raise ValueError(f"Multiple main assemblies in {folder}")

    entries = {}
    for path in files(folder):
        name = path.relative_to(folder).as_posix()
        if "/" in name and name.split("/")[0] in {"Assets", "images", "LICENSES"}:
            entries[name] = path
        elif "/" not in name and (path.suffix in {".dll", ".json", ".md"} or name == "LICENSE"):
            if name not in HOST_DLLS:
                entries[name] = path
    required = {
        f"{entry}.dll", f"{entry}.json", f"{entry}.deps.json",
        "Aaa.Ktisis.dll", "GLib.dll", "AaaMirror.Client.dll", "AaaMirror.Star.dll",
        "datachannel.dll", "images/icon.png", "Assets/mt_c0101b0001_a.mtrl",
        "LICENSE", "LICENSES/HMapSync-AGPL-3.0.txt", "LICENSES/Ktisis-embedded.txt",
        "LICENSES/MessagePack-2.5.302-LICENSE.txt", "LICENSES/Microsoft.NET.StringTools-17.6.3-LICENSE.txt",
    }
    for name in (f"{entry}.deps.json", "Aaa.Ktisis.deps.json", "GLib.deps.json"):
        deps = json.loads(entries[name].read_text(encoding="utf-8"))
        for package in deps["targets"][deps["runtimeTarget"]["name"]].values():
            required.update(Path(lib).name for lib in package.get("runtime", {}))
    missing = required - entries.keys() - HOST_DLLS
    if missing:
        raise FileNotFoundError(f"{archive.name}: {sorted(missing)}")
    entries["QA.md"] = ROOT / "delivery/AAA-FULL-RELEASE-QA.md"
    entries["SOURCE-COMMIT.txt"] = (source_commit + "\n").encode()
    entries["SHA256SUMS.txt"] = checksums(entries)
    write_zip_checked(archive, entries)
    return folder / f"{entry}.dll"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("build_root", type=Path)
    parser.add_argument("commit")
    args = parser.parse_args()
    build = args.build_root.resolve()
    commit = subprocess.check_output(["git", "rev-parse", f"{args.commit}^{{commit}}"], cwd=ROOT, text=True).strip()
    if subprocess.check_output(["git", "diff", "--name-only", commit], cwd=ROOT, text=True).strip():
        raise ValueError("Working source differs from the requested commit")

    repo = json.loads((ROOT / "repo.json").read_text(encoding="utf-8"))[0]
    prefix = f"AAA-v{repo['AssemblyVersion']}-R41"
    products = {}
    for folder, entry, suffix in (
        ("CN758", "AAA", "CN758-QA"),
        ("CN759", "AAA", "CN759-QA"),
        ("CN759-DALAMUD", "TimelineRecorder", "CN759-DALAMUD"),
    ):
        archive = build / f"{prefix}-{suffix}.zip"
        if entry == "TimelineRecorder" and not all(
            repo[key].rsplit("/", 1)[-1] == archive.name for key in ("DownloadLinkInstall", "DownloadLinkUpdate")
        ):
            raise ValueError("Repository installer URI does not match the artifact")
        dll = package_client(build / folder, archive, entry, repo, commit)
        products[archive.name] = archive
        products[f"{folder}/{dll.name}"] = dll

    relay = build / f"{prefix}-RELAY-linux-x64.zip"
    entries = {path.name: path for path in files(build / "RELAY-linux-x64") if not path.name.endswith(".lock.json")}
    if not {"ActorMirrorRelay", "ActorMirrorRelay.dll", "ActorMirrorRelay.runtimeconfig.json", "AaaMirror.Client.dll"} <= entries.keys():
        raise FileNotFoundError("Incomplete relay publish output")
    entries["LICENSE"] = ROOT / "LICENSE"
    entries["THIRD_PARTY_NOTICES.md"] = ROOT / "src/THIRD_PARTY_NOTICES.md"
    entries["AAA-FULL-OVERVIEW.md"] = ROOT / "docs/AAA-FULL-OVERVIEW.md"
    entries["SOURCE-COMMIT.txt"] = (commit + "\n").encode()
    write_zip_checked(relay, entries)
    products[relay.name] = relay
    source = build / f"{prefix}-SOURCE.zip"
    subprocess.run(["git", "archive", "--format=zip", "-o", str(source), commit], cwd=ROOT, check=True)
    with ZipFile(source) as archive:
        if archive.testzip() or any("tour" in Path(name).name.lower() for name in archive.namelist()):
            raise ValueError("Source archive integrity or scope mismatch")
    products[source.name] = source
    (build / "SHA256SUMS.txt").write_bytes(checksums(products))


if __name__ == "__main__":
    main()
