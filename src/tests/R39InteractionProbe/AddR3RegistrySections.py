import json
from pathlib import Path

base = Path(r"D:\CODEX\2026-08-13\l-ff14\research-cn758\phase2\client\game\Evercold-Character-ID-R3")
registry = json.loads((base / "registry.json").read_text(encoding="utf-8"))
target = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\src\source\Brio.Upstream\Data\EvercoldCharacterAssets.cn758.json")

data = json.loads(target.read_text(encoding="utf-8-sig"))
if "Skills" not in data:
    data["Skills"] = [
        {"ActionId": row["actionId"], "Label": row.get("label") or f"EX6 Action {row['actionId']}"}
        for row in registry["actions"]
    ]
    data["Monsters"] = [
        {
            "Model": row["model"],
            "Row": row["row"],
            "NameId": row.get("nameId", 0),
            "Label": row.get("label") or f"EX6 m{row['model']:04d}",
            "ModelPath": row.get("modelPath", ""),
        }
        for row in registry["monsters"]
    ]
target.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
print("skills", len(data["Skills"]), "monsters", len(data["Monsters"]))
