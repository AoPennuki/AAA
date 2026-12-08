import json
from collections import Counter
from pathlib import Path

path = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\src\source\Brio.Upstream\Data\EvercoldCharacterAssets.cn758.json")
data = json.loads(path.read_text(encoding="utf-8"))

hair = data["Hair"]
equipment = data["Equipment"]
print("hair sample:", hair[0])
print("equipment sample:", equipment[0])
print("equipment models:", len({entry.get("Model") for entry in equipment}))
print("equipment keys:", sorted(equipment[0]))
print("hair keys:", sorted(hair[0]))

ids = Counter(entry.get("Id") or entry.get("FeatureId") or entry.get("CustomizeRowId") for entry in hair)
print("hair id buckets:", sorted({k for k in ids if k is not None})[:10])
print("move sample:", data["ActionTimelineMoves"][0])
