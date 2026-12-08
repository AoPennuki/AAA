from pathlib import Path

ROOT = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa")
EDITS = [
    ("src/mirror-server/V3/RoomPairing.cs",
     "private const int MaxMembers = 128;",
     "private const int MaxMembers = 240;"),
    ("src/mirror-transport/TransportSocket.cs",
     "internal const int StandardActorRecords = 16;",
     "internal const int StandardActorRecords = 192;"),
    ("src/mirror-transport/TransportSocket.cs",
     "internal const int ExtendedDutyActorRecords = 32;",
     "internal const int ExtendedDutyActorRecords = 48;"),
    ("src/mirror-server/V3/TransportEndpoints.cs",
     'app.Configuration.GetValue("MirrorV3:MaxSubscribersPerRoom", 8), 1, 128)',
     'app.Configuration.GetValue("MirrorV3:MaxSubscribersPerRoom", 240), 1, 512)'),
    ("src/mirror-server/Program.cs",
     'app.Configuration.GetValue("Mirror:MaxConnections", 32), 1, 512)',
     'app.Configuration.GetValue("Mirror:MaxConnections", 512), 1, 512)'),
]

for relative, old, new in EDITS:
    path = ROOT / relative
    text = path.read_text(encoding="utf-8-sig")
    if old not in text:
        print("MISS", relative, old[:50])
        continue
    path.write_text(text.replace(old, new, 1), encoding="utf-8")
    print("ok", relative)

for relative in ("src/mirror-transport/TransportSocket.cs", "src/mirror-server/V3/RoomPairing.cs",
                 "src/mirror-server/V3/TransportEndpoints.cs", "src/mirror-server/Program.cs"):
    path = ROOT / relative
    for number, line in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
        if any(key in line for key in ("MaxMembers =", "StandardActorRecords =", "ExtendedDutyActorRecords =",
                                        "MaxSubscribersPerRoom", "MaxConnections")):
            print(f"{relative}:{number}: {line.strip()[:120]}")
