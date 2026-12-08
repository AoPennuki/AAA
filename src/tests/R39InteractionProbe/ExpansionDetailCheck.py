import re
from pathlib import Path

path = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\src\source\TimelineRecorder.Game\WorldModelNames.Expansion.cs")
text = path.read_text(encoding="utf-8")
print("lines", text.count("\n"))

for number in ("98", "93", "608"):
    hits = [m.start() for m in re.finditer(r",\s*" + number + r"\s*[,)]", text)]
    print(number, "hits", len(hits))

for match in re.finditer(r"new\(.*?Agrius.*?,", text):
    line_start = text.rfind("\n", 0, match.start()) + 1
    line_end = text.find("\n", match.end())
    print(text[line_start:line_end].strip())

for match in re.finditer(r"Dalriada\w*", text):
    line_start = text.rfind("\n", 0, match.start()) + 1
    line_end = text.find("\n", match.end())
    print(text[line_start:line_end].strip())
