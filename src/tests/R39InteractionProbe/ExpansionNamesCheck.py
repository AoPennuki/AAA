import re
from pathlib import Path

src = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\src\source\TimelineRecorder.Game\WorldModelNames.Expansion.cs")
text = src.read_text(encoding="utf-8")

names = ["阿格里俄斯", "银泪湖", "达尔里阿达", "水晶塔", "阿济兹拉", "巴埃萨", "v7f1", "密约之塔"]
for name in names:
    hits = [m.start() for m in re.finditer(re.escape(name), text)]
    print(f"{name}: {len(hits)} occurrences")

print("\n-- assembly names with placement counts --")
for match in re.finditer(r'new\("([^"]+)",\s*(\d+),', text):
    print(match.group(1), match.group(2))

print("\n-- IsWholeMap entries --")
print(text.count("IsWholeMap: true"))
