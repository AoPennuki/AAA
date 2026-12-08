"""Apply the scene-access split to the current worktree file, preserving its exact bytes."""
from pathlib import Path

REPO = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa")
REL = REPO / "src/source/TimelineRecorder/Plugin.cs"
MUTATING = {117, 145, 149, 158, 166, 191}

raw = REL.read_bytes()
lines = raw.splitlines(keepends=True)
changed = 0
for number in sorted(MUTATING):
    index = number - 1
    if b"hyAccess.CanReadScene" in lines[index]:
        lines[index] = lines[index].replace(b"hyAccess.CanReadScene", b"hyAccess.CanWriteScene")
        changed += 1
REL.write_bytes(b"".join(lines))
print("split applied:", changed)
