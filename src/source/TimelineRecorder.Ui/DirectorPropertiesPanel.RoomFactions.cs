#nullable enable
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.V3;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private static readonly RoomFaction[] RoomFactionChoices =
        [RoomFaction.Team1, RoomFaction.Team2, RoomFaction.Team3, RoomFaction.Team4, RoomFaction.Neutral];

    private static void DrawRoomFactions(AaaMirrorRuntime relay, AaaMirrorRuntime.View room)
    {
        if (!UiLayout.Header("房间阵营###room_factions", initialOpen: false)) return;
        if (room.Factions is not { } view)
        {
            ImGui.TextDisabled(room.Roster.Members.Length == 0 ? "正在读取房间状态" : "当前房间未启用阵营同步");
            return;
        }
        foreach (var member in room.Roster.Members)
        {
            ImGui.PushID(member.Id.ToString("N"));
            var group = RoomFactions.Of(view.Assignments, member.Id);
            string name = relay.MemberDisplayName(member);
            if (member.Id == room.MemberId) ImGui.TextUnformatted(name + " · 自己");
            else
            {
                var (label, color) = RoomFactions.Between(view.Assignments, room.MemberId, member.Id) switch
                {
                    RoomRelation.Friendly => ("友方", new Vector4(.49f, .81f, 1, 1)),
                    RoomRelation.Hostile => ("敌对", new Vector4(1, .44f, .43f, 1)),
                    _ => ("中立", new Vector4(.75f, .75f, .75f, 1))
                };
                ImGui.TextColored(color, $"{name} · {label}");
            }
            if (room.Hosting)
            {
                ImGui.BeginDisabled(view.Writing);
                ImGui.SetNextItemWidth(-1);
                if (ImGui.BeginCombo("##faction", FactionLabel(group)))
                {
                    foreach (var choice in RoomFactionChoices)
                        if (ImGui.Selectable(FactionLabel(choice), group == choice))
                            relay.SetRoomFaction(member.Id, choice);
                    ImGui.EndCombo();
                }
                ImGui.EndDisabled();
            }
            else ImGui.TextDisabled(FactionLabel(group));
            ImGui.PopID();
        }
        if (view.Writing) ImGui.TextDisabled("正在同步阵营");
        else if (view.Status != null) ImGui.TextWrapped(view.Status);
    }

    private static string FactionLabel(RoomFaction faction) =>
        faction == RoomFaction.Neutral ? "中立" : $"阵营 {(int)faction}";
}
