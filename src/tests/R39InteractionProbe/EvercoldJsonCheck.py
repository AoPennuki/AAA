import json
from pathlib import Path

path = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\src\source\Brio.Upstream\Data\EvercoldCharacterAssets.cn758.json")
data = json.loads(path.read_text(encoding="utf-8"))
print("top keys:", list(data)[:10])
for key, value in data.items():
    if isinstance(value, list):
        print(f"{key}: list {len(value)}")
    elif isinstance(value, dict):
        print(f"{key}: dict {len(value)}")
    else:
        print(key, type(value).__name__, str(value)[:60])

hairstyles = data.get("Hairstyles") or data.get("hairstyles") or []
gear = data.get("Gear") or data.get("gear") or []
vfx = data.get("Vfx") or data.get("vfx") or data.get("VFX") or []
actions = data.get("Actions") or data.get("actions") or []
print("sample hairstyle:", hairstyles[0] if hairstyles else None)
print("sample gear:", gear[0] if gear else None)
print("sample vfx:", vfx[0] if vfx else None)
print("sample action:", actions[0] if actions else None)
