import re
from pathlib import Path

dll = Path(r"M:\CODEX\2026-07-05\d-downloads-anamnesis-5-imchillin-anamnesis\outputs\Anamnesis-legacy-unlocked-win-x64\Anamnesis.dll")
data = dll.read_bytes()
pattern = re.compile((b"(?:[\x20-\x7e]\x00){3,}"))
for match in pattern.finditer(data):
    try:
        text = match.group().decode("utf-16-le")
    except Exception:
        continue
    if "hack" in text.lower() or "Hack" in text:
        print(repr(text))
