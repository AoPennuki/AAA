import re
from pathlib import Path

dll = Path(r"M:\CODEX\2026-07-05\d-downloads-anamnesis-5-imchillin-anamnesis\outputs\Anamnesis-legacy-unlocked-win-x64\Anamnesis.dll")
data = dll.read_bytes()

# .NET user strings are UTF-16LE; pull printable runs and keep the interesting ones.
pattern = re.compile((b"(?:[\x20-\x7e]\x00){4,}"))
found = set()
for match in pattern.finditer(data):
    try:
        text = match.group().decode("utf-16-le")
    except Exception:
        continue
    if any(key in text for key in ("Player", "player")):
        found.add(text)
    elif "NPC" in text or "Npc" in text:
        found.add(text)

hits = sorted(f for f in found if len(f) < 90)
for text in hits:
    if any(key in text for key in ("Hair", "NPC", "Npc", "Player", "player", "Model", "Appearance", "Customize")):
        print(text)
print("total", len(hits))
