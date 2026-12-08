import os

src = r"D:\CODEX\2026-08-13\l-ff14\work\aaa-r40-world-groups-source"
cur = r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa"
files = [
    "src/source/TimelineRecorder.Game/WorldModelNames.cs",
    "src/source/TimelineRecorder.Game/WorldModelMapCatalog.cs",
    "src/source/TimelineRecorder.Game/WorldModelMapCatalog.Cache.cs",
    "src/source/TimelineRecorder.Game/WorldModelAssembly.cs",
    "src/source/TimelineRecorder.Ui/MapWorldModelSelector.cs",
    "src/source/TimelineRecorder.Ui/WorldModelHoverPreview.cs",
    "src/tests/R39InteractionProbe/WorldAssemblyPickerProbe.cs",
    "src/tests/R39InteractionProbe/ScenePlacementReadinessProbe.cs",
]


def eol(data):
    return (data.count(b"\r\n"), data.count(b"\n") - data.count(b"\r\n"), data[:3] == b"\xef\xbb\xbf")


for name in files:
    a = open(os.path.join(src, name), "rb").read()
    b = open(os.path.join(cur, name), "rb").read()
    print(os.path.basename(name), "src", eol(a), "cur", eol(b))
