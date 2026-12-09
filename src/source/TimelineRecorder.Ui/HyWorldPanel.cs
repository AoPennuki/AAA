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

internal sealed class HyWorldPanel(HyWorldRuntime runtime, HyMotion motion, HyMounts mounts, ITextureProvider textures,
    NativeDutyReplay replay, Action<string> openReplay)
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
    private RoomAreaOffer? announcedArea;
    private string replayPath = "";

    internal void Toggle() => show = !show;
    internal void OpenDocked() => openDocked = true;

    internal void DrawNativeReplay()
    {
        if (!UiLayout.Header(UiText.T("原生副本观战", "Native Duty Replay", "コンテンツのネイティブリプレイ") +
            "###aaa_native_duty_replay", initialOpen: false)) return;
        ImGui.TextWrapped(UiText.T("在本地游戏任务回放中使用同一份录像。此入口与房间区域同步独立。",
            "Play the matching recording in the game's local Duty Recorder. This control is separate from room area sync.",
            "ゲーム内のコンテンツリプレイで同じ記録を再生してください。この操作はルームのエリア同期とは独立しています。"));
        ImGui.InputTextWithHint("##native_duty_replay_path", UiText.T("录像文件的完整路径",
            "Full path to the replay file", "リプレイファイルのフルパス"), ref replayPath, 1024);
        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(replayPath));
        if (ImGui.Button(UiText.T("打开本地录像", "Open Local Replay", "ローカルリプレイを開く") + "###aaa_open_replay"))
            openReplay(replayPath);
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button(UiText.T("停止增量读取", "Stop Feeding Replay", "追加データの読み込みを停止") + "###aaa_stop_replay"))
            openReplay("off");
        ImGui.TextWrapped(replay.Status);
    }

    internal void DrawRoomArea(AaaMirrorRuntime relay, AaaMirrorRuntime.View room)
    {
        string restore = UiText.T("恢复原生地图", "Return to Original Area", "元のエリアに戻る");
        if (room.AreaOffer is not { } area || runtime.Catalog.Find(area.Territory) is not { } selected)
        {
            if (runtime.HasVisit && ImGui.Button(restore + "###aaa_room_return")) runtime.QueueReturn();
            return;
        }
        ImGui.TextUnformatted(UiText.T($"房主所在区域 · {selected.Label}", $"Host Area · {selected.Label}",
            $"ホストのエリア · {selected.Label}"));
        if (selected.IsHousing) ImGui.TextWrapped(UiText.T("当前不支持加载房主的住宅实例。",
            "The host's housing instance cannot be loaded here.", "ホストのハウジングインスタンスはここから読み込めません。"));
        ImGui.BeginDisabled(selected.IsHousing || runtime.Busy);
        if (ImGui.Button(UiText.T("前往房主区域", "Visit Host Area", "ホストのエリアに移動") + "###aaa_room_visit"))
            runtime.QueueRoomArea(area, relay.ReadRoomAreaOffer);
        ImGui.EndDisabled();
        if (runtime.HasVisit)
        {
            UiLayout.SameLineIfButtonFits(UiLayout.ButtonLabelWidth(restore));
            if (ImGui.Button(restore + "###aaa_room_return")) runtime.QueueReturn();
        }
        if (runtime.RoomAreaEntryError is { } error) ImGui.TextWrapped(error);
    }

    internal bool DrawRoomAreaPrompt(AaaMirrorRuntime relay)
    {
        var room = relay.Snapshot;
        if (!room.HasRoom || room.Hosting) { announcedArea = null; return false; }
        if (room.AreaOffer is not { } area ||
            runtime.Catalog.Find(area.Territory) is not { IsHousing: false }) return false;
        string popup = UiText.T("房主所在区域", "Host Area", "ホストのエリア") + "###aaa_room_area_prompt";
        if (announcedArea == null || !area.SameArea(announcedArea.Value))
        {
            announcedArea = area;
            ImGui.OpenPopup(popup);
        }
        if (!ImGui.BeginPopup(popup)) return false;
        DrawRoomArea(relay, room);
        if (ImGui.Button(UiText.T("关闭", "Close", "閉じる") + "###aaa_room_area_close")) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
        return true;
    }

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

    private void DrawTabs(bool compact)
    {
        if (!ImGui.BeginTabBar("##hy_world_pages")) return;
        if (ImGui.BeginTabItem("地图")) { DrawContents(compact); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("自由行动")) { DrawMotion(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("坐骑")) { DrawMounts(compact); ImGui.EndTabItem(); }
        ImGui.EndTabBar();
    }

    private void DrawMotion()
    {
        if (motion.Status.Length != 0) ImGui.TextWrapped(motion.Status);
        if (motion.FlightStatus.Length != 0) ImGui.TextWrapped(motion.FlightStatus);
        ImGui.BeginDisabled(!runtime.CanControlActor);
        bool ghost = motion.GhostActive;
        if (ImGui.Checkbox("幽灵移动", ref ghost)) motion.QueueGhost(ghost);
        if (ghost)
        {
            float speed = motion.GhostSpeed;
            if (ImGui.SliderFloat("幽灵速度", ref speed, 3, 30, "%.1f")) motion.SetGhostSpeed(speed);
            ImGui.TextWrapped("WASD 平移，空格上升，Shift 下降。");
        }
        ImGui.BeginDisabled(ghost);
        DrawFlightCheckbox("坐骑飞行／无坐骑飞行");
        if (motion.AllowFlight) ImGui.TextWrapped("地面连按两次空格起飞。");
        ImGui.EndDisabled();
        if (ImGui.Button("刷新角色姿态")) motion.QueueRefresh();
        ImGui.BeginDisabled(ghost);
        bool noclip = motion.Noclip;
        if (ImGui.Checkbox("无碰撞", ref noclip)) motion.QueueNoclip(noclip);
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
    }

    private void DrawFlightCheckbox(string label)
    {
        bool flight = motion.AllowFlight;
        if (ImGui.Checkbox(label, ref flight)) motion.QueueFlight(flight);
    }

    private unsafe void DrawMounts(bool compact)
    {
        if (mounts.Status.Length != 0) ImGui.TextWrapped(mounts.Status);
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint("##hy_mount_filter", "搜索坐骑名称或编号", ref mountSearch, 80);
        if (mountSearch != indexedMountSearch)
        {
            indexedMountSearch = mountSearch;
            mountMatches = mounts.Catalog.Search(mountSearch).ToArray();
        }
        float height = compact ? ImGui.GetTextLineHeightWithSpacing() * 6 : Math.Max(95f, ImGui.GetContentRegionAvail().Y - 77f);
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

    private unsafe void DrawContents(bool compact)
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
        float height = compact ? ImGui.GetTextLineHeightWithSpacing() * 6 : Math.Max(100f, ImGui.GetContentRegionAvail().Y - 110f);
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
