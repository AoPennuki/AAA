"""Package the R40 client with its matching source after the Release build."""
import argparse
import csv
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import zipfile


PROJECT = Path(__file__).resolve().parent.parent
NAME = "AAA-R40-UNIFIED-QA"
UPSTREAM_SHA = "f62459344c41597ffbf7a7abc8124e595ad4bc84"
RTC_SHA = "3BBD04F5AF9059DED21DD7E0A76237040463E45DF475261AB33BF281C0BA9727"
IGNORED = {"bin", "obj", ".git", ".vs", ".idea", "__pycache__", "testresults"}
HOST_DLLS = {"Dalamud.dll", "Dalamud.Bindings.ImGui.dll", "Dalamud.Bindings.ImPlot.dll",
             "Dalamud.Bindings.ImGuizmo.dll", "FFXIVClientStructs.dll", "Lumina.dll",
             "Lumina.Excel.dll", "InteropGenerator.Runtime.dll", "Newtonsoft.Json.dll"}


def sha(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest().upper()


def files(folder):
    for directory, dirs, names in os.walk(folder):
        dirs[:] = sorted(d for d in dirs if d.lower() not in IGNORED)
        for name in sorted(names):
            file = Path(directory, name)
            if file.is_file() and file.suffix.lower() not in {".pdb", ".user", ".pyc"}:
                yield file


def write_zip_checked(path, entries):
    # Stage outside the published archive. A failed check leaves the preceding archive in place.
    tmp = path.with_suffix(".partial")
    with zipfile.ZipFile(tmp, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=4) as z:
        for name, file in sorted(entries.items()):
            if isinstance(file, bytes):
                z.writestr(name, file)
            else:
                z.write(file, name)
    with zipfile.ZipFile(tmp) as z:
        if set(z.namelist()) != set(entries):
            raise ValueError(f"Archive inventory mismatch: {path.name}")
        for name, file in entries.items():
            expected = hashlib.sha256(file).hexdigest().upper() if isinstance(file, bytes) else sha(file)
            with z.open(name) as f:
                if hashlib.file_digest(f, "sha256").hexdigest().upper() != expected:
                    raise ValueError(f"Archive member mismatch: {name}")
    tmp.replace(path)


def checked_parity(original, port, output):
    previous = port / "HMAPSYNC_FULL_SOURCE_PARITY.csv"
    with previous.open(encoding="utf-8-sig", newline="") as f:
        table = csv.DictReader(f)
        header, rows = table.fieldnames, list(table)
    entries = {}
    for row in rows:
        if row["UpstreamCommit"] != UPSTREAM_SHA:
            raise ValueError("Unexpected upstream revision")
        name = row["OriginalPath"].replace("\\", "/").split("HMapSync_UPSTREAM_FULL_f624593/", 1)[1]
        source, adapted = original / name, port / name
        if sha(source) != row["OriginalSHA256"].upper():
            raise ValueError(f"Original file hash mismatch: {name}")
        row["OriginalPath"] = f"HMapSync_UPSTREAM_FULL_f624593/{name}"
        row["PortedPath"] = f"HMapSync_FULL_PORT_CN758/{name}"
        row["PortedSHA256"] = sha(adapted)
        row["SourceParity"] = "IDENTICAL" if row["OriginalSHA256"] == row["PortedSHA256"] else "ADAPTED"
        entries[row["OriginalPath"]] = source
    if len(entries) != 88:
        raise ValueError("Incomplete upstream source inventory")
    with output.open("w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, header, lineterminator="\n")
        writer.writeheader()
        writer.writerows(rows)
    return entries


def package_relay(edition, artifacts, relay, control_probe):
    entries = {name: relay / name for name in (
        "ActorMirrorRelay.dll", "ActorMirrorRelay.deps.json", "ActorMirrorRelay.runtimeconfig.json",
        "ActorMirrorRelay.staticwebassets.endpoints.json")}
    for name in ("AaaMirror.Client.Smoke.dll", "AaaMirror.Client.Smoke.deps.json",
                 "AaaMirror.Client.Smoke.runtimeconfig.json", "AaaMirror.Client.dll"):
        entries["probe/" + name] = control_probe / name
    entries["LICENSE"] = PROJECT / "src/LICENSE"
    entries["THIRD_PARTY_NOTICES.md"] = PROJECT / "src/THIRD_PARTY_NOTICES.md"
    entries["NETWORK_V2_COMPATIBILITY.md"] = PROJECT / "NETWORK_V2_COMPATIBILITY.md"
    entries["SHA256SUMS.txt"] = "".join(f"{sha(file)}  {name}\n" for name, file in sorted(entries.items())).encode()
    archive = artifacts / (edition + "-RELAY.zip")
    write_zip_checked(archive, entries)
    return archive


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--build", type=Path, default=PROJECT / "validation/build")
    parser.add_argument("--upstream", type=Path, required=True)
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--name", default=NAME)
    parser.add_argument("--qa-markdown", type=Path, default=PROJECT / "delivery/QA.md")
    parser.add_argument("--runtime-only", action="store_true")
    parser.add_argument("--loopback-server", type=Path)
    parser.add_argument("--relay-build", type=Path)
    parser.add_argument("--control-probe", type=Path)
    args = parser.parse_args()
    if bool(args.relay_build) != bool(args.control_probe):
        parser.error("--relay-build and --control-probe must be supplied together")
    if args.runtime_only and (args.name == NAME or args.relay_build):
        parser.error("--runtime-only needs a distinct named client package without --relay-build")
    if args.loopback_server and not args.runtime_only:
        parser.error("--loopback-server is for the separate loopback runtime package")
    if not re.fullmatch(r"AAA-[A-Z0-9-]+-QA", args.name):
        parser.error("--name must be an AAA QA package name")
    edition = args.name.removesuffix("-QA")
    build, src = args.build.resolve(), PROJECT / "src"
    port, rtc = PROJECT / "HMapSync_FULL_PORT_CN758", PROJECT / "runtime-input/datachannel.dll"
    artifacts = PROJECT / "artifacts"
    runtime = artifacts / args.name
    runtime.mkdir(parents=True, exist_ok=True)
    source_zip = artifacts / (edition + "-SOURCE.zip")
    runtime_zip = artifacts / (args.name + ".zip")
    dll = build / "AAA.dll"
    evidence = json.loads(args.evidence.read_text(encoding="utf-8-sig"))
    if sha(dll) != evidence["dllSha256"] or sha(rtc) != RTC_SHA:
        raise ValueError("Evidence or native dependency belongs to a different binary")
    plugin = json.loads((build / "AAA.json").read_text(encoding="utf-8-sig"))
    if plugin["InternalName"] != "TimelineRecorder" or "R40" not in str(plugin):
        raise ValueError("Plugin release identity mismatch")
    if evidence.get("assemblyVersion") and plugin["AssemblyVersion"] != evidence["assemblyVersion"]:
        raise ValueError("Manifest and verified assembly versions differ")
    if (build / "TimelineRecorder.dll").exists() or (build / "HMSync.dll").exists():
        raise ValueError("More than one main plugin in build directory")
    allowed = {".dll", ".json"}
    runtime_inputs = {p.name: p for p in build.iterdir() if p.is_file() and p.suffix.lower() in allowed}
    for folder in (build / "images", build / "LICENSES", build / "Assets"):
        runtime_inputs.update({p.relative_to(build).as_posix(): p for p in files(folder)})
    runtime_inputs.update({p.relative_to(src).as_posix(): p for p in files(src / "LICENSES")})
    for f in files(PROJECT / "delivery/licenses"):
        runtime_inputs[f"LICENSES/{f.name}"] = f
    runtime_inputs["datachannel.dll"] = rtc
    runtime_inputs["LICENSE"] = src / "LICENSE"
    runtime_inputs["THIRD_PARTY_NOTICES.md"] = src / "THIRD_PARTY_NOTICES.md"
    runtime_inputs["THIRD_PARTY_DELTA.md"] = src / "THIRD_PARTY_DELTA.md"
    runtime_inputs["R40_NOTICES.md"] = PROJECT / "delivery/R40_NOTICES.md"
    if args.loopback_server:
        relay_files = ("ActorMirrorRelay.dll", "ActorMirrorRelay.deps.json", "ActorMirrorRelay.runtimeconfig.json",
                       "ActorMirrorRelay.staticwebassets.endpoints.json")
        relay = args.loopback_server / relay_files[0]
        if sha(relay) != evidence.get("relayDllSha256"):
            raise ValueError("Loopback relay evidence belongs to a different binary")
        runtime_inputs.update({f"loopback-relay/{name}": args.loopback_server / name for name in relay_files})
        runtime_inputs["Start-AAA-Native-QA.cmd"] = PROJECT / "delivery/Start-AAA-Native-QA.cmd"
    for key in ("AAA.dll", "AAA.json", "AAA.deps.json", "AaaMirror.Client.dll", "AaaMirror.Star.dll",
                "images/icon.png", "LICENSES/HMapSync-AGPL-3.0.txt", "LICENSES/MessagePack-2.5.302-LICENSE.txt",
                "LICENSES/Microsoft.NET.StringTools-17.6.3-LICENSE.txt"):
        if key not in runtime_inputs:
            raise FileNotFoundError(key)
    if tuple(map(int, plugin["AssemblyVersion"].split("."))) >= (3, 0, 6, 3):
        for key in ("Aaa.Ktisis.dll", "GLib.dll", "Assets/mt_c0101b0001_a.mtrl",
                    "LICENSES/Ktisis-embedded.txt", "LICENSES/GLib-embedded.txt", "LICENSES/KamiToolKit-1.1.18.txt"):
            if key not in runtime_inputs:
                raise FileNotFoundError(key)
        if any(name.lower() in {"ktisis.json", "aaa.ktisis.json", "ktisis.dll"} for name in runtime_inputs):
            raise ValueError("The integrated distribution must expose only the AAA plugin entry")
    deps = json.loads((build / "AAA.deps.json").read_text(encoding="utf-8-sig"))
    runtime_target = deps["targets"][deps["runtimeTarget"]["name"]]
    for package in runtime_target.values():
        for lib in package.get("runtime", {}):
            if Path(lib).name not in runtime_inputs and Path(lib).name not in HOST_DLLS:
                raise FileNotFoundError(f"Missing runtime dependency: {lib}")
    for name, file in runtime_inputs.items():
        dest = runtime / name
        dest.parent.mkdir(parents=True, exist_ok=True)
        if not dest.exists() or sha(file) != sha(dest):
            shutil.copyfile(file, dest)
    shutil.copyfile(args.evidence, runtime / "QA.json")
    shutil.copyfile(args.qa_markdown, runtime / "QA.md")
    runtime_names = set(runtime_inputs) | {"QA.json", "QA.md", "SHA256SUMS.txt"}
    extras = {p.relative_to(runtime).as_posix() for p in files(runtime)} - runtime_names
    if extras:
        raise ValueError(f"Unexpected file in distribution folder: {sorted(extras)}")
    checks = runtime / "SHA256SUMS.txt"
    checks.write_text("".join(f"{sha(runtime / n)}  {n}\n" for n in sorted(runtime_names - {checks.name})),
                      encoding="utf-8", newline="\n")
    write_zip_checked(runtime_zip, {n: runtime / n for n in runtime_names})

    checksum_file = artifacts / ("SHA256SUMS.txt" if args.name == NAME else edition + "-SHA256SUMS.txt")
    products = [runtime / "AAA.dll", runtime_zip]
    if args.runtime_only:
        write_checksums(checksum_file, artifacts, products)
        print(f"{len(runtime_names)} runtime entries")
        print(checksum_file.read_text())
        return

    parity = artifacts / ("FULL_SOURCE_PARITY.csv" if args.name == NAME else edition + "-FULL_SOURCE_PARITY.csv")
    source_entries = checked_parity(args.upstream, port, parity)
    for folder in (src, port, PROJECT / "runtime-input"):
        for f in files(folder):
            source_entries[f.relative_to(PROJECT).as_posix()] = f
    source_entries["HMapSync_FULL_PORT_CN758/HMAPSYNC_FULL_SOURCE_PARITY.csv"] = parity
    build_inputs = ["build-r40.ps1", "relay-endpoint.txt"]
    if args.name == NAME:
        build_inputs.append("assemble-r40.py")
    for filename in build_inputs:
        file = PROJECT / filename
        if not file.is_file():
            raise FileNotFoundError(file)
        source_entries[filename] = file
    for name in ("package.py", "R40_NOTICES.md"):
        source_entries[f"delivery/{name}"] = PROJECT / "delivery" / name
    source_entries["delivery/Start-AAA-Native-QA.cmd"] = PROJECT / "delivery/Start-AAA-Native-QA.cmd"
    native_check = PROJECT / "tools/check_world_native_signatures.py"
    if native_check.is_file():
        source_entries["tools/check_world_native_signatures.py"] = native_check
    source_entries["delivery/QA.md"] = args.qa_markdown
    for f in files(PROJECT / "delivery/licenses"):
        source_entries[f"delivery/licenses/{f.name}"] = f
    source_entries["delivery/QA.json"] = args.evidence
    evidence_files = [evidence["publicWssR40"]["report"], *evidence.get("vfxBaseline", {}).get("screenshots", []),
                      *evidence.get("supportingFiles", [])]
    for name in evidence_files:
        evidence_file = (PROJECT / name).resolve()
        if not evidence_file.is_relative_to(PROJECT) or not evidence_file.is_file():
            raise ValueError(f"Invalid evidence path: {name}")
        source_entries[evidence_file.relative_to(PROJECT).as_posix()] = evidence_file
    for filename in ("README.md", "BUILD.md"):
        source_entries[filename] = PROJECT / filename
    source_entries["LICENSE"] = src / "LICENSE"
    write_zip_checked(source_zip, source_entries)
    products += [source_zip, parity]
    if args.relay_build:
        if sha(args.relay_build / "ActorMirrorRelay.dll") != evidence["relayDllSha256"]:
            raise ValueError("Relay evidence belongs to a different binary")
        products.append(package_relay(edition, artifacts, args.relay_build, args.control_probe))
    write_checksums(checksum_file, artifacts, products)
    print(f"{len(runtime_names)} runtime entries, {len(source_entries)} corresponding source entries")
    print(checksum_file.read_text())


def write_checksums(path, directory, products):
    path.write_text("".join(f"{sha(file)}  {file.relative_to(directory).as_posix()}\n" for file in products),
                    encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()
