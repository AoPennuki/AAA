#nullable enable
using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using TimelineRecorder.Game;
using TimelineRecorder.Game.Hyperborea;
using TimelineRecorder.Mirror;

namespace TimelineRecorder.Ui;

internal sealed partial class HyWorldPanel(HyWorldRuntime runtime, HyMotion motion, HyMounts mounts,
    ITextureProvider textures, HyCarpet carpet, IGameGui gameGui)
{
    private bool show;
    private bool openDocked;
    private string search = "";
    private HyMap[] matches = [];
    private string? indexedSearch;
    private HyMap? map;
    private int stage = -1;
    private string mountSearch = "";
    private string? indexedMountSearch;
    private HyMountOption[] mountMatches = [];
    private HyMountOption? selectedMount;
    private Guid? travelRole;

    internal void Toggle() => show = !show;
    internal void HideFloating() => show = false;

    internal void DrawRoomTravel(AaaMirrorRuntime relay, AaaMirrorRuntime.View room, bool compact)
    {
        if (room.AreaOffer is { } area && runtime.Catalog.Find(area.Territory) is { IsHousing: false } && !runtime.Busy)
        {
            ImGui.BeginDisabled(!runtime.IsCurrentTerritory(area.Territory) && runtime.PublicEntryRestriction != null);
            if (ImGui.SmallButton(UiText.T("前往房主区域", "Visit Host Area", "ホストのエリアに移動") + "###aaa_room_visit"))
                runtime.QueueRoomArea(area, relay.ReadRoomAreaOffer);
            ImGui.EndDisabled();
        }

        if (compact && room.ActorAreas is { Length: > 0 } available)
        {
            var destinations = available.Where(HasRoomActorPosition).ToArray();
            if (destinations.Length != 0)
            {
                var selected = destinations.FirstOrDefault(actor => actor.Role == travelRole, destinations[0]);
                string Name(Guid role) => room.Roster.Roles.FirstOrDefault(entry => entry.Id == role)?.Name ?? "";
                ImGui.SetNextItemWidth(-1);
                if (ImGui.BeginCombo("##aaa_room_travel_actor", Name(selected.Role)))
                {
                    foreach (var actor in destinations)
                    {
                        ImGui.PushID(actor.Role.ToString("N"));
                        if (ImGui.Selectable(Name(actor.Role), actor.Role == selected.Role))
                        {
                            travelRole = actor.Role;
                            selected = actor;
                        }
                        ImGui.PopID();
                    }
                    ImGui.EndCombo();
                }
                DrawRoomActorTravel(relay, selected);
            }
        }

        if (runtime.HasVisit && !runtime.Busy && ImGui.SmallButton(UiText.T("恢复原生地图", "Return to Original Area",
            "元のエリアに戻る") + "###aaa_room_return")) runtime.QueueReturn();
        if (runtime.RoomAreaEntryError is { } error) ImGui.TextWrapped(error);
    }

    private bool HasRoomActorPosition(RoomAreaOffer offer) =>
        offer.Position is { } point && HyWorldRuntime.ValidPosition(point) &&
        runtime.Catalog.Find(offer.Territory) is { IsHousing: false };

    internal void DrawRoomActorTravel(AaaMirrorRuntime relay, RoomAreaOffer area)
    {
        ImGui.BeginDisabled(runtime.Busy || !HasRoomActorPosition(area) || runtime.PublicEntryRestriction != null);
        if (ImGui.SmallButton(UiText.T("前往角色位置", "Go to Actor", "キャラクターの位置に移動") +
            "###aaa_room_go_to_actor"))
            runtime.QueueRoomArea(area, () => relay.ReadRoomActorArea(area.Role), goToActor: true);
        ImGui.EndDisabled();
    }

    internal void DrawEmbedded()
    {
        ImGui.Separator();
        if (!UiLayout.Header(UiText.T("自由世界", "Free World", "自由世界") + "###aaa_room_free_world", initialOpen: true))
            return;
        if (runtime.Busy) DrawContents(compact: false);
        else DrawTabs(compact: false, embedded: true);
    }
    internal void OpenDocked() => openDocked = true;

    internal void DrawDocked()
    {
        if (openDocked) ImGui.SetNextItemOpen(true, ImGuiCond.Always);
        openDocked = false;
        if (runtime.Busy || !UiLayout.Header("自由世界###aaa_hy_tools")) return;
        DrawTabs(compact: true);
    }

    internal bool Draw(bool allowFloating = true)
    {
        if (!runtime.Busy && (!show || !allowFloating)) return false;
        ImGui.SetNextWindowSize(new(490, 440), ImGuiCond.FirstUseEver);
        bool expanded = runtime.Busy
            ? ImGui.Begin("自由世界###aaa_hyperborea", ImGuiWindowFlags.NoCollapse)
            : ImGui.Begin("自由世界###aaa_hyperborea", ref show);
        try
        {
            if (expanded && runtime.Busy) DrawContents(compact: false);
            else if (expanded) DrawTabs(compact: false);
            return ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows);
        }
        finally { ImGui.End(); }
    }

    private void DrawTabs(bool compact, bool embedded = false)
    {
        if (runtime.PublicEntryRestriction is { } restriction)
        {
            ImGui.TextWrapped(restriction);
            return;
        }
        if (!ImGui.BeginTabBar("##hy_world_pages")) return;
        if (ImGui.BeginTabItem("地图")) { DrawContents(compact, embedded); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("自由行动")) { DrawMotion(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("坐骑")) { DrawMounts(compact, embedded); ImGui.EndTabItem(); }
        ImGui.EndTabBar();
    }

    private void DrawMotion()
    {
        if (motion.Status.Length != 0) ImGui.TextWrapped(motion.Status);
        if (motion.FlightStatus.Length != 0) ImGui.TextWrapped(motion.FlightStatus);
        ImGui.BeginDisabled(!runtime.CanControlActor);
        bool ghost = motion.GhostActive;
        ImGui.BeginDisabled(ghost);
        DrawFlightCheckbox("坐骑飞行／无坐骑飞行");
        if (motion.AllowFlight) ImGui.TextWrapped("地面连按两次空格起飞。");
        ImGui.EndDisabled();
        if (ImGui.Button("刷新角色姿态")) motion.QueueRefresh();
        ImGui.BeginDisabled(ghost);
        bool noclip = motion.Noclip;
        if (ImGui.Checkbox("无碰撞", ref noclip)) motion.QueueNoclip(noclip);
        ImGui.EndDisabled();
        UiLayout.SameLineIfButtonFits(UiLayout.ButtonLabelWidth("幽灵移动") + ImGui.GetFrameHeight());
        if (ImGui.Checkbox("幽灵移动", ref ghost)) motion.QueueGhost(ghost);
        if (ghost)
        {
            float speed = motion.GhostSpeed;
            if (ImGui.SliderFloat("幽灵速度", ref speed, 3, 30, "%.1f")) motion.SetGhostSpeed(speed);
            ImGui.TextWrapped("WASD 平移，空格上升，Shift 下降。");
        }
        ImGui.BeginDisabled(ghost);
        var settings = motion.Settings;
        float moveSpeed = settings.GroundSpeed;
        float height = settings.JumpHeight;
        float takeoff = settings.TakeoffSpeed;
        float fall = settings.FallSpeed;
        float jumpAnimation = settings.JumpAnimationSpeed;
        float animation = settings.AnimationSpeed;
        // One slider drives ground speed, air speed and jump inertia together.
        bool edited = ImGui.SliderFloat("速度", ref moveSpeed, .1f, 30f, "%.2fx");
        edited |= ImGui.SliderFloat("跳跃高度", ref height, .25f, 10f, "%.2fx");
        edited |= ImGui.SliderFloat("起跳速度", ref takeoff, .1f, 3f, "%.2fx");
        edited |= ImGui.SliderFloat("坠落速度", ref fall, .1f, 3f, "%.2fx");
        edited |= ImGui.SliderFloat("跳跃动画速度", ref jumpAnimation, .1f, 3f, "%.2fx");
        edited |= ImGui.SliderFloat("移动动画速度", ref animation, .1f, 3f, "%.2fx");
        if (edited) motion.Configure(HyMotionSettings.Uniform(moveSpeed) with
        {
            JumpHeight = height, TakeoffSpeed = takeoff, FallSpeed = fall,
            JumpAnimationSpeed = jumpAnimation, AnimationSpeed = animation,
        });
        ImGui.EndDisabled();
        if (ImGui.Button("恢复默认移动")) motion.QueueReset();
        ImGui.EndDisabled();
        DrawCarpetControls();
    }

    private void DrawFlightCheckbox(string label)
    {
        bool flight = motion.AllowFlight;
        if (ImGui.Checkbox(label, ref flight)) motion.QueueFlight(flight);
    }

    private unsafe void DrawMounts(bool compact, bool embedded)
    {
        if (mounts.Status.Length != 0) ImGui.TextWrapped(mounts.Status);
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint("##hy_mount_filter", "搜索坐骑名称或编号", ref mountSearch, 80);
        if (mountSearch != indexedMountSearch)
        {
            indexedMountSearch = mountSearch;
            mountMatches = mounts.Catalog.Search(mountSearch).ToArray();
        }
        float height = embedded
            ? Math.Clamp(mountMatches.Length, 1, 9) * ImGui.GetTextLineHeightWithSpacing()
            : compact ? ImGui.GetTextLineHeightWithSpacing() * 6 : Math.Max(95f, ImGui.GetContentRegionAvail().Y - 77f);
        if (ImGui.BeginChild("##hy_mounts", new(0, height), false))
        {
            var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
            try
            {
                clipper.Begin(mountMatches.Length);
                while (clipper.Step())
                    for (int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                    {
                        var row = mountMatches[i];
                        if (ImGui.Selectable($"{row.Name} [{row.Id}]##hy_mount_{row.Id}", selectedMount == row))
                            selectedMount = row;
                    }
            }
            finally { clipper.Destroy(); }
        }
        ImGui.EndChild();
        if (selectedMount is { } selected && selected.Icon != 0 &&
            textures.GetFromGameIcon(selected.Icon).GetWrapOrEmpty() is { } icon)
        {
            ImGui.Image(icon.Handle, new Vector2(32, 32));
            ImGui.SameLine();
        }
        ImGui.BeginDisabled(selectedMount == null);
        if (ImGui.Button("召唤 / 切换")) mounts.QueueMount(selectedMount!.Id);
        ImGui.EndDisabled();
        UiLayout.SameLineIfButtonFits(UiLayout.ButtonLabelWidth("下马"));
        if (ImGui.Button("下马")) mounts.QueueMount(0);
        UiLayout.SameLineIfButtonFits(UiLayout.ButtonLabelWidth("恢复进入前坐骑"));
        ImGui.BeginDisabled(!mounts.HasState);
        if (ImGui.Button("恢复进入前坐骑")) mounts.QueueRestore();
        ImGui.EndDisabled();
    }

    private unsafe void DrawContents(bool compact, bool embedded = false)
    {
        runtime.RequestEntryCheck();
        var unavailable = runtime.HasVisit ? null : runtime.EntryBlockReason;
        if (unavailable != null) ImGui.TextWrapped(unavailable);
        else if (runtime.Status.Length != 0) ImGui.TextWrapped(runtime.Status);
        ImGui.BeginDisabled(unavailable != null || runtime.Busy || map == null);
        if (ImGui.Button("加载地图") && map is { } selected) runtime.QueueEnter(selected, stage);
        ImGui.EndDisabled();
        if (runtime.HasVisit || runtime.Enabled)
        {
            string label = runtime.HasVisit ? "恢复原地图" : "关闭自由世界";
            UiLayout.SameLineIfButtonFits(UiLayout.ButtonLabelWidth(label));
            if (ImGui.Button(label)) runtime.QueueReturn();
        }
        if (runtime.Busy) return;
        UiLayout.SameLineIfButtonFits(UiLayout.ButtonLabelWidth("飞行") + ImGui.GetFrameHeight());
        ImGui.BeginDisabled(motion.GhostActive);
        DrawFlightCheckbox("飞行");
        ImGui.EndDisabled();

        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint("##hy_filter", "搜索地图名称、区域编号或类型", ref search, 120);
        if (search != indexedSearch)
        {
            indexedSearch = search;
            matches = runtime.Catalog.Search(search).Where(row => !row.IsHousing).ToArray();
        }
        float height = embedded
            ? Math.Clamp(matches.Length, 1, 12) * ImGui.GetTextLineHeightWithSpacing()
            : compact ? ImGui.GetTextLineHeightWithSpacing() * 6 : Math.Max(100f, ImGui.GetContentRegionAvail().Y - 110f);
        if (ImGui.BeginChild("hy_maps", new(0, height), false))
        {
            var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
            try
            {
                clipper.Begin(matches.Length);
                while (clipper.Step())
                    for (int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                    {
                        HyMap row = matches[i];
                        if (!ImGui.Selectable($"{row.Label}##hy_map_{row.Id}", map == row)) continue;
                        map = row;
                        stage = -1;
                    }
            }
            finally { clipper.Destroy(); }
        }
        ImGui.EndChild();
        if (map == null) return;
        if (DrawStages(map) && runtime.Destination == map && runtime.CanControlActor) runtime.QueuePhase(stage);
    }

    private bool DrawStages(HyMap selected)
    {
        if (selected.Phases.Length == 0) return false;
        bool changed = false;
        string display = stage < 0 ? "原版" : Letter(stage);
        if (!ImGui.BeginCombo("阶段##hy_stage", display)) return false;
        if (runtime.Destination != selected && ImGui.Selectable("原版", stage < 0)) { stage = -1; changed = true; }
        for (int i = 0; i < selected.Phases.Length; i++)
        {
            if (!ImGui.Selectable(Letter(i), stage == i)) continue;
            stage = i;
            changed = true;
        }
        ImGui.EndCombo();
        return changed;
    }

    private static string Letter(int index) => index < 26 ? ((char)('A' + index)).ToString() : (index + 1).ToString();
}
