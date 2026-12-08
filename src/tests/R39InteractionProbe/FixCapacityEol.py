import subprocess
from pathlib import Path

ROOT = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa")
FILES = [
    "src/mirror-server/Program.cs",
    "src/mirror-server/V3/RoomPairing.cs",
    "src/mirror-server/V3/TransportEndpoints.cs",
    "src/mirror-transport/TransportSocket.cs",
]
EDITS = [
    ("src/mirror-server/V3/RoomPairing.cs",
     b"private const int MaxMembers = 128;",
     b"private const int MaxMembers = 240;"),
    ("src/mirror-transport/TransportSocket.cs",
     b"internal const int StandardActorRecords = 16;",
     b"internal const int StandardActorRecords = 192;"),
    ("src/mirror-transport/TransportSocket.cs",
     b"internal const int ExtendedDutyActorRecords = 32;",
     b"internal const int ExtendedDutyActorRecords = 48;"),
    ("src/mirror-server/V3/TransportEndpoints.cs",
     b'GetValue("MirrorV3:MaxSubscribersPerRoom", 8), 1, 128)',
     b'GetValue("MirrorV3:MaxSubscribersPerRoom", 240), 1, 512)'),
    ("src/mirror-server/Program.cs",
     b'GetValue("Mirror:MaxConnections", 32), 1, 512)',
     b'GetValue("Mirror:MaxConnections", 512), 1, 512)'),
]

subprocess.run(["git", "reset", "--soft", "HEAD~1"], cwd=ROOT, check=True)
subprocess.run(["git", "checkout", "HEAD", "--", *FILES], cwd=ROOT, check=True)

for relative, old, new in EDITS:
    path = ROOT / relative
    data = path.read_bytes()
    if old not in data:
        print("MISS", relative)
        continue
    path.write_bytes(data.replace(old, new, 1))
    print("ok", relative)

for relative in FILES:
    data = (ROOT / relative).read_bytes()
    print(relative, "crlf", data.count(b"\r\n"), "lf", data.count(b"\n") - data.count(b"\r\n"))
