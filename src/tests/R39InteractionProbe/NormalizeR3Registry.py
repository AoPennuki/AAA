import json
from pathlib import Path

path = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\src\source\Brio.Upstream\Data\EvercoldCharacterAssets.cn758.json")
data = json.loads(path.read_text(encoding="utf-8-sig"))
for monster in data["Monsters"]:
    if monster.get("NameId") is None:
        monster["NameId"] = 0
    if not monster.get("Label"):
        monster["Label"] = f"EX6 m{monster['Model']:04d}"
    if not monster.get("ModelPath"):
        monster["ModelPath"] = ""
for skill in data["Skills"]:
    if not skill.get("Label"):
        skill["Label"] = f"EX6 Action {skill['ActionId']}"
path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
print("normalized", len(data["Monsters"]), len(data["Skills"]))
