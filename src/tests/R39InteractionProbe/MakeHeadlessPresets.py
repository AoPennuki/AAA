import json
from pathlib import Path

root = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\validation\headless-presets")
root.mkdir(parents=True, exist_ok=True)
rooms = [
    ("v7f1", 1347, "永夏岛 v7f1"),
    ("v7f3", 1349, "永夏岛 v7f3"),
    ("v7t1", 1353, "永夏岛 v7t1"),
    ("q7f2", 1352, "永夏岛 q7f2"),
]
for key, territory, name in rooms:
    preset = {
        "Version": 1,
        "Name": name,
        "TerritoryType": territory,
        "TerritoryCode": key,
        "SpawnPosition": {"X": 0.0, "Y": 0.0, "Z": 0.0},
        "SpawnRotation": 0.0,
        "ShowCycleSeconds": 600.0,
        "CreatedUtc": "2026-12-08T09:00:00.0000000Z",
        "BuildStamp": "headless-smoke",
        "Project": {
            "Version": 1,
            "ProjectName": name,
            "Duration": 600.0,
            "Actors": [],
            "SceneObjects": [],
            "Camera": {},
            "World": {"MinuteOfDay": 720, "ApplyTime": True, "ApplyWeather": True, "WeatherId": 2},
            "Director": {},
        },
    }
    path = root / f"{key}.json"
    path.write_text(json.dumps(preset, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print("wrote", path)
