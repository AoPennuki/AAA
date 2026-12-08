"""Re-apply the room UI change on the LF file, keeping the repository line endings."""
from __future__ import annotations

import subprocess
from pathlib import Path

REPO = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa")
REL = "src/source/TimelineRecorder.Ui/DirectorPropertiesPanel.ActorMirror.cs"
PATH = REPO / REL

subprocess.run(["git", "reset", "--soft", "HEAD~1"], cwd=REPO, check=True)
subprocess.run(["git", "checkout", "HEAD", "--", REL], cwd=REPO, check=True)

raw = PATH.read_bytes()

old_join = (
    b"        if (!room.HasRoom && !room.Busy)\n"
    b"        {\n"
    b"            ImGui.BeginDisabled(!room.RelayAvailable);\n"
    b"            if (ImGui.Button(\"\xe5\x88\x9b\xe5\xbb\xba\xe6\x88\xbf\xe9\x97\xb4\")) { joining = false; relay.Create(); }\n"
)
new_join = (
    b"        if (!room.HasRoom && !room.Busy)\n"
    b"        {\n"
    b"            // Room code entry is always visible: type or paste a code and press \xe5\x8a\xa0\xe5\x85\xa5\xe6\x88\xbf\xe9\x97\xb4 once.\n"
    b"            ImGui.BeginDisabled(!room.RelayAvailable);\n"
    b"            if (ImGui.Button(\"\xe5\x88\x9b\xe5\xbb\xba\xe6\x88\xbf\xe9\x97\xb4\")) relay.Create();\n"
    b"            ImGui.InputTextWithHint(\"##room_code\", \"\xe7\xb2\x98\xe8\xb4\xb4\xe6\x88\xbf\xe9\x97\xb4\xe7\xa0\x81\", ref relayInvitation, 128);\n"
    b"            ImGui.BeginDisabled(!AaaMirrorRuntime.IsRoomCode(relayInvitation));\n"
    b"            if (ImGui.Button(\"\xe5\x8a\xa0\xe5\x85\xa5\xe6\x88\xbf\xe9\x97\xb4\"))\n"
    b"            {\n"
    b"                relay.Join(relayInvitation);\n"
    b"                relayInvitation = \"\";\n"
    b"            }\n"
    b"            ImGui.EndDisabled();\n"
    b"            ImGui.EndDisabled();\n"
    b"        }\n"
)
assert old_join in raw, "join block anchor missing"
raw = raw.replace(old_join, new_join)

# drop the now-unused toggling block that followed the old buttons
old_body = (
    b"            ImGui.SameLine();\n"
    b"            if (ImGui.Button(\"\xe5\x8a\xa0\xe5\x85\xa5\xe6\x88\xbf\xe9\x97\xb4\")) joining = true;\n"
    b"            if (joining)\n"
    b"            {\n"
    b"                ImGui.InputTextWithHint(\"##room_code\", \"\xe7\xb2\x98\xe8\xb4\xb4\xe6\x88\xbf\xe9\x97\xb4\xe7\xa0\x81\", ref relayInvitation, 128);\n"
    b"                ImGui.BeginDisabled(!AaaMirrorRuntime.IsRoomCode(relayInvitation));\n"
    b"                if (ImGui.Button(\"\xe5\x8a\xa0\xe5\x85\xa5\")) { relay.Join(relayInvitation); relayInvitation = \"\"; joining = false; }\n"
    b"                ImGui.EndDisabled();\n"
    b"            }\n"
    b"            ImGui.EndDisabled();\n"
    b"        }\n"
)
if old_body in raw:
    raw = raw.replace(old_body, b"")
else:
    print("note: leftover join body already removed by the anchor replacement")

# leave button right after the copy button (host) and for guests
old_copy = (
    b"                if (ImGui.Button(\"\xe5\xa4\x8d\xe5\x88\xb6\xe6\x88\xbf\xe9\x97\xb4\xe7\xa0\x81\")) CopyMirrorText(code, code);\n"
    b"                if (mirrorCopiedRoomCode == code)\n"
)
new_copy = (
    b"                if (ImGui.Button(\"\xe5\xa4\x8d\xe5\x88\xb6\xe6\x88\xbf\xe9\x97\xb4\xe7\xa0\x81\")) CopyMirrorText(code, code);\n"
    b"                ImGui.SameLine();\n"
    b"                if (ImGui.SmallButton(\"\xe9\x80\x80\xe5\x87\xba\xe6\x88\xbf\xe9\x97\xb4\"))\n"
    b"                {\n"
    b"                    mirrorCopiedRoomCode = mirrorClipboardFallback = null;\n"
    b"                    relay.Leave();\n"
    b"                }\n"
    b"                if (mirrorCopiedRoomCode == code)\n"
)
assert old_copy in raw, "copy button anchor missing"
raw = raw.replace(old_copy, new_copy)

old_guest_end = (
    b"            }\n"
    b"            ImGui.TextUnformatted(\"\xe5\x9c\xa8\xe7\xba\xbf\xe6\x88\x90\xe5\x91\x98\");\n"
)
new_guest_end = (
    b"            }\n"
    b"            else if (ImGui.SmallButton(\"\xe9\x80\x80\xe5\x87\xba\xe6\x88\xbf\xe9\x97\xb4\"))\n"
    b"            {\n"
    b"                mirrorCopiedRoomCode = mirrorClipboardFallback = null;\n"
    b"                relay.Leave();\n"
    b"            }\n"
    b"            ImGui.TextUnformatted(\"\xe5\x9c\xa8\xe7\xba\xbf\xe6\x88\x90\xe5\x91\x98\");\n"
)
assert old_guest_end in raw, "guest anchor missing"
raw = raw.replace(old_guest_end, new_guest_end, 1)

old_tail = (
    b"        if ((room.HasRoom || room.Busy) && ImGui.SmallButton(room.HasRoom ? \"\xe9\x80\x80\xe5\x87\xba\xe6\x88\xbf\xe9\x97\xb4\" : \"\xe5\x8f\x96\xe6\xb6\x88\xe8\xbf\x9e\xe6\x8e\xa5\"))\n"
)
new_tail = (
    b"        if (!room.HasRoom && room.Busy && ImGui.SmallButton(\"\xe5\x8f\x96\xe6\xb6\x88\xe8\xbf\x9e\xe6\x8e\xa5\"))\n"
)
assert old_tail in raw, "tail anchor missing"
raw = raw.replace(old_tail, new_tail)

raw = raw.replace(b"    private bool joining;\n", b"")

PATH.write_bytes(raw)
print("room UI reapplied, bytes:", len(raw))
