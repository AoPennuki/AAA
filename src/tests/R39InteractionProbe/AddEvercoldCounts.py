from pathlib import Path

path = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\src\source\TimelineRecorder.Game\EvercoldCharacterCatalog.cs")
text = path.read_text(encoding="utf-8")
marker = "    // Offline verification hook"
if marker in text:
    print("already present")
else:
    body = text.rstrip()
    assert body.endswith("}")
    insertion = (
        "\n"
        "    // Offline verification hook: counts come straight from the embedded registry.\n"
        "    internal static (int Hair, int Equipment, int Vfx) Counts()\n"
        "    {\n"
        "        var entries = Entries.Value;\n"
        "        return (entries.Hair.Length, entries.Equipment.Length, entries.Vfx.Length);\n"
        "    }\n"
    )
    body = body[:-1] + insertion + "}\n"
    path.write_text(body, encoding="utf-8")
    print("counts helper added")
