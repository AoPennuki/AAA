#if !HIDE_ACTOR_MIRROR
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Mirror.V3;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private static Vector4 RoomActorIdColor(MirrorNativeActorKind kind) => kind switch
    {
        MirrorNativeActorKind.Player => new(.39f, .74f, 1f, 1f),
        MirrorNativeActorKind.Npc => new(.49f, .91f, .52f, 1f),
        _ => new(1f, .39f, .37f, 1f)
    };

    internal unsafe void DrawRoomActorNameplates()
    {
        if (!UiLayout.Current.ShowRoomActorNames || window.RelayMirror is not { Snapshot.HasRoom: true } room) return;
        var manager = CameraManager.Instance();
        var active = manager == null ? null : manager->GetActiveCamera();
        if (active == null || active->CameraBase.SceneCamera.RenderCamera == null) return;
        var scene = &active->CameraBase.SceneCamera;
        var viewport = ImGui.GetMainViewport();
        var draw = ImGui.GetBackgroundDrawList(viewport);
        foreach (var (role, actor) in room.ReadNativeRoleNameplates())
        {
            if (room.ReadNativeRoleLabel(role) == null ||
                !controller.TryReadModelBounds(actor, out _, out var position, out float height, out _) ||
                !scene->WorldToScreen(position + Vector3.UnitY * (height + .15f), out var screen)) continue;
            var point = viewport.Pos + (Vector2)screen;
            string text = actor.DisplayName;
            point.X -= ImGui.CalcTextSize(text).X / 2;
            uint outline = ImGui.GetColorU32(new Vector4(0, 0, 0, .95f));
            draw.AddText(point + Vector2.UnitX, outline, text);
            draw.AddText(point - Vector2.UnitX, outline, text);
            draw.AddText(point + Vector2.UnitY, outline, text);
            draw.AddText(point - Vector2.UnitY, outline, text);
            draw.AddText(point, ImGui.GetColorU32(new Vector4(.84f, .95f, 1f, 1f)), text);
        }
    }
}
#endif
