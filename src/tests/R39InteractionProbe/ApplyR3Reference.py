import json
from pathlib import Path

REF = Path(r"D:\FF14\EX6-AAA-ID-Reference-20261208")
TARGET = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\src\source\Brio.Upstream\Data\EvercoldCharacterAssets.cn758.json")

registry = json.loads((REF / "Evercold-EX6-JobRegistry.json").read_text(encoding="utf-8-sig"))
data = json.loads(TARGET.read_text(encoding="utf-8-sig"))

data["Skills"] = [
    {
        "ActionId": action["actionId"],
        "Group": action.get("Group") or "",
        "Name": action.get("Name") or action.get("label") or f"EX6 Action {action['actionId']}",
        "CastTimelineId": action.get("castTimelineId") or 0,
        "ReleaseTimelineId": action.get("releaseTimelineId") or 0,
        "HitTimelineId": action.get("hitTimelineId") or 0,
    }
    for action in registry["Actions"]
]
data["Monsters"] = [
    {
        "Model": monster["model"],
        "Row": monster["row"],
        "NameId": monster.get("nameId") or 0,
        "Group": monster.get("Group") or "",
        "Name": monster.get("Name") or monster.get("label") or f"EX6 m{monster['model']:04d}",
        "ModelPath": monster.get("modelPath") or "",
    }
    for monster in registry["Monsters"]
]
data["Moves"] = [
    {"Id": move["Id"], "Group": move.get("Group") or "", "Name": move.get("Name") or f"移动8.0 {move['Id']}"}
    for move in registry["Moves"]
]

TARGET.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
print("skills", len(data["Skills"]), "monsters", len(data["Monsters"]), "moves", len(data["Moves"]))
print("sample skill:", data["Skills"][0])
print("sample monster:", data["Monsters"][0])
