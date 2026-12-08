from pathlib import Path

root = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\src\source")
for path in root.rglob("*.cs"):
    text = path.read_text(encoding="utf-8-sig", errors="ignore")
    if "HairMakeType" in text:
        for number, line in enumerate(text.splitlines(), 1):
            if "HairMakeType" in line:
                print(path.name, number, line.strip()[:150])
