import json
from collections import Counter
from pathlib import Path

path = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\src\source\Brio.Upstream\Data\EvercoldCharacterAssets.cn758.json")
data = json.loads(path.read_text(encoding="utf-8"))
equipment = data["Equipment"]

codes = Counter(entry["Code"] for entry in equipment)
print("distinct equipment codes:", len(codes))
print("slots:", Counter(entry["Slot"] for entry in equipment))
parts = sum(len(entry.get("Models", [])) for entry in equipment)
print("nested model parts:", parts)

for entry in equipment:
    if entry["Code"] in ("e8824", "e0920"):
        print(entry["Code"], entry["Slot"], "variants", entry["Variant"], "models", len(entry["Models"]))
        print("  first model:", entry["Models"][0]["Model"])

hand = [entry for entry in equipment if entry["Slot"] == "Hand"]
print("hand entries:", len(hand), sorted({entry["Code"] for entry in hand})[:8])
