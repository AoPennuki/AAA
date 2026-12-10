#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private string mirrorRoomCode = "";
    private string mirrorInvite = "";
    private string mirrorShareAddress = "";
    private string mirrorDirectAddress = "";
    private int mirrorDirectPort = 42690;
    private string? mirrorCopiedRoomCode;
    private string? mirrorClipboardFallback;

    private string relayInvitation = "";
    private string? roomAliasInput;
    private bool roomAliasInvalid;
    private bool nativeTestsOpen;

    internal void ToggleNativeTests() => nativeTestsOpen = !nativeTestsOpen;

    internal bool DrawNativeTestsWindow()
    {
        if (!nativeTestsOpen) return false;
        ImGui.SetNextWindowSize(new Vector2(400, 245), ImGuiCond.FirstUseEver);
        bool expanded = ImGui.Begin("原生载体测试###aaa_native_carrier_tests", ref nativeTestsOpen);
        try
        {
            if (expanded) DrawNativeEntityResearch(fold: false);
            return ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows);
        }
        finally { ImGui.End(); }
    }

    private void DrawActorMirror(TimelineActorEntity? selected)
    {
        if (window.RelayMirror is not { } relay ||
            !UiLayout.Header(UiText.T("联机", "Multiplayer"), initialOpen: false)) return;
        DrawMultiplayerControls(relay, selected);
        DrawReceivedActor(selected);
    }

    private bool multiplayerWindowOpen;
    private Vector2 multiplayerWindowAnchor;

    internal bool MultiplayerWindowOpen => multiplayerWindowOpen;

    internal bool ToggleMultiplayerWindow(Vector2 anchor)
    {
        multiplayerWindowOpen = !multiplayerWindowOpen;
        multiplayerWindowAnchor = anchor;
        if (multiplayerWindowOpen) window.HyWorld?.HideFloating();
        return multiplayerWindowOpen;
    }

    internal void CloseMultiplayerWindow() => multiplayerWindowOpen = false;

    internal bool DrawMultiplayerWindow()
    {
        if (!multiplayerWindowOpen || window.RelayMirror is not { } relay) return false;
        var viewport = ImGui.GetMainViewport();
        float scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        float width = Math.Min(220 * scale, viewport.WorkSize.X);
        float maxHeight = Math.Min(520 * scale, viewport.WorkSize.Y);
        var maxSize = new Vector2(width, maxHeight);
        var position = Vector2.Clamp(multiplayerWindowAnchor, viewport.WorkPos, viewport.WorkPos + viewport.WorkSize - maxSize);
        ImGui.SetNextWindowPos(position, ImGuiCond.Appearing);
        ImGui.SetNextWindowSizeConstraints(new Vector2(width, 0), maxSize);
        bool expanded = ImGui.Begin(UiText.T("联机", "Multiplayer", "マルチプレイ") + "###aaa_mini_room_world",
            ref multiplayerWindowOpen, ImGuiWindowFlags.AlwaysAutoResize);
        bool hovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows);
        if (expanded)
        {
            ImGui.BeginDisabled(window.ActorMirror?.NeedsLayout == true);
            DrawRelayRoom(relay, relay.Snapshot, compact: true);
            ImGui.EndDisabled();
            DrawReceivedActor(controller.SelectedActorWorkspaceEntry);
            window.HyWorld?.DrawEmbedded();
        }
        ImGui.End();
        return hovered;
    }

    private void DrawMultiplayerControls(AaaMirrorRuntime relay, TimelineActorEntity? selected)
    {
        if (selected != null && controller.IsMirrorActorPinned(selected)) selected = null;
        var room = relay.Snapshot;
        var local = window.ActorMirror;
        var star = local?.Snapshot;
        bool usingStar = star is { InRoom: true } or { LocalPreview: true } or { Busy: true };
        if (!usingStar)
        {
            ImGui.BeginDisabled(local?.NeedsLayout == true);
            DrawRelayRoom(relay, room, compact: false);
            ImGui.EndDisabled();
        }
        if (local == null || star == null) return;

        bool relayActive = room.HasRoom || room.Busy || relay.NeedsLayout || !relay.ShutdownCompletion.IsCompleted;
        if (room.HasRoom)
        {
            bool preview = room.ShowPreview;
            if (ImGui.Checkbox("显示自身镜像", ref preview)) relay.SetPreview(preview, UiLayout.Current.OwnMirrorDisplay);
            if (preview && DrawOwnMirrorDisplay(local)) relay.SetPreview(true, UiLayout.Current.OwnMirrorDisplay);
        }
        else DrawLocalMirrorControls(local, star, selected, relayActive);
        if (star.LocalPreview)
            ImGui.TextWrapped(star.Status);
        else if (!relayActive && (usingStar || UiLayout.Header(UiText.T("高级设置", "Advanced settings"), initialOpen: false)))
        {
            DrawLegacyActorMirror(selected);
            DrawNativeEntityResearch();
        }
    }

    private void DrawRoomAlias(AaaMirrorRuntime relay)
    {
        roomAliasInput ??= UiLayout.Current.MultiplayerAlias ?? "";
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputTextWithHint("##aaa_room_alias",
            UiText.T("我的联机显示名（留空用游戏名）", "My room name (blank uses game name)", "自分の表示名（空欄でゲーム内の名前）"),
            ref roomAliasInput, 64, ImGuiInputTextFlags.EnterReturnsTrue))
        {
            roomAliasInvalid = !AaaMirrorRuntime.TryNormalizeRoomAlias(roomAliasInput, out string alias);
            if (!roomAliasInvalid)
            {
                roomAliasInput = alias;
                UiLayout.Current.MultiplayerAlias = alias;
                relay.SetOwnRoomAlias(alias);
                UiLayout.Save();
            }
        }
        if (roomAliasInvalid)
            ImGui.TextWrapped(UiText.T("名称太长或含控制字符。", "The name is too long or contains control characters.", "名前が長すぎるか、制御文字が含まれています。"));
        else if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("按回车应用到其他玩家看到的镜像名。", "Press Enter to update the name others see.", "Enter キーで他のプレイヤーに表示される名前を更新します。"));
    }

    private void DrawNativeEntityResearch(bool fold = true)
    {
        if (controller.LocalRoomEntities is not { } native ||
            fold && !UiLayout.Header("原生实体实验", initialOpen: false)) return;
        ImGui.TextWrapped(native.Status);
        if (native.TargetPlacement is { } placement) ImGui.TextUnformatted(placement);
        ImGui.TextWrapped(UiText.T("单击镜像选择，蓝色轮廓为 AAA 本地反馈。",
            "Click to select with a local blue AAA outline.", "クリックで選択し、青い輪郭で AAA の選択状態を表示します。"));
        if (ImGui.SmallButton("生成测试玩家"))
            native.RunOnFramework(() => controller.SpawnLocalRoomSample(MirrorNativeActorKind.Player));
        ImGui.SameLine();
        if (ImGui.SmallButton("从目标生成 NPC"))
            native.RunOnFramework(() => controller.SpawnLocalRoomSample(MirrorNativeActorKind.Npc));
        ImGui.SameLine();
        if (ImGui.SmallButton("从目标生成怪物"))
            native.RunOnFramework(() => controller.SpawnLocalRoomSample(MirrorNativeActorKind.Hostile));
    }

    private void DrawRelayRoom(AaaMirrorRuntime relay, AaaMirrorRuntime.View room, bool compact)
    {
        if (!room.HasRoom && !room.Busy)
        {
            // Room code entry is always visible: type or paste a code and press 加入房间 once.
            ImGui.BeginDisabled(!room.RelayAvailable);
            if (ImGui.Button(UiText.T("创建房间", "Create Room", "ルームを作成") + "###aaa_relay_create")) relay.Create();
            string hint = relay.DefaultRoomCode ?? UiText.T("粘贴房间码", "Paste room code", "ルームコードを貼り付け");
            if (compact) ImGui.SetNextItemWidth(-1f);
            ImGui.InputTextWithHint("##room_code", hint, ref relayInvitation, 128);
            ImGui.BeginDisabled(!AaaMirrorRuntime.IsRoomCode(AaaMirrorRuntime.EffectiveRoomCode(relayInvitation, relay.DefaultRoomCode)));
            if (ImGui.Button(UiText.T("加入房间", "Join Room", "ルームに参加") + "###aaa_relay_join"))
            {
                relay.Join(relayInvitation);
                relayInvitation = "";
            }
            ImGui.EndDisabled();
            ImGui.EndDisabled();
        }
        if (room.HasRoom)
        {
            if (ImGui.SmallButton(UiText.T("退出房间", "Leave Room", "ルームから退出") + "###aaa_relay_leave"))
            {
                mirrorCopiedRoomCode = mirrorClipboardFallback = null;
                relay.Leave();
            }
            if (room.Hosting && room.Invitation is { } code)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(UiText.T("复制房间码", "Copy Room Code", "ルームコードをコピー") + "###aaa_relay_copy")) CopyMirrorText(code, code);
                if (mirrorCopiedRoomCode == code)
                {
                    if (mirrorClipboardFallback is { } fallback)
                        ImGui.InputText("##copy_room", ref fallback, 128, ImGuiInputTextFlags.ReadOnly);
                    else ImGui.TextDisabled(UiText.T("已复制", "Copied", "コピーしました"));
                }
            }
            window.HyWorld?.DrawRoomTravel(relay, room, compact);
            if (!compact) DrawSharedRoomContent(relay, room);
        }
        if (!room.HasRoom && room.Busy && ImGui.SmallButton(UiText.T("取消连接", "Cancel Connection", "接続をキャンセル") + "###aaa_relay_cancel"))
        {
            mirrorCopiedRoomCode = mirrorClipboardFallback = null;
            relay.Leave();
        }
        if (!string.IsNullOrWhiteSpace(room.Status)) ImGui.TextWrapped(room.Status);
        if (compact)
        {
            ImGui.TextUnformatted(UiText.T("联机显示名", "Room Display Name", "ルーム表示名"));
            DrawRoomAlias(relay);
            return;
        }
        DrawRoomDetails(relay, room);
    }

    private void DrawSharedRoomContent(AaaMirrorRuntime relay, AaaMirrorRuntime.View room)
    {
        DrawRoomAlias(relay);
        ImGui.TextUnformatted(UiText.T("共享角色", "Shared Actors", "共有キャラクター"));
        if (room.Roster.Roles.Length == 0)
            ImGui.TextDisabled(UiText.T("正在读取玩家角色", "Loading player characters", "プレイヤーキャラクターを取得中"));
        foreach (var role in room.Roster.Roles)
        {
            if (role.Owner == room.MemberId && role.Id != room.PlayerRole) continue;
            var owner = System.Array.Find(room.Roster.Members, member => member.Id == role.Owner);
            bool peer = owner != null && relay.IsPeerPlayer(role.Id, owner.Id);
            string name = owner != null && (peer || role.Id == room.PlayerRole) ? relay.MemberDisplayName(owner) : role.Name;
            ImGui.TextUnformatted(name);
            if (window.HyWorld is { } world &&
                room.ActorAreas?.FirstOrDefault(area => area.Role == role.Id) is { Role: var id } area && id != Guid.Empty)
            {
                ImGui.SameLine();
                ImGui.PushID(id.ToString("N"));
                world.DrawRoomActorTravel(relay, area);
                ImGui.PopID();
            }
        }
        foreach (var entry in room.LocalActors ?? [])
        {
            ImGui.PushID(entry.Id);
            ImGui.TextUnformatted($"{entry.Name} · {ShareStatus(entry.Paused, entry.Published)}");
            ImGui.SameLine();
            if (ImGui.SmallButton(entry.Paused ? "恢复" : "暂停")) relay.SetActorSharing(entry.Paused, entry.Id);
            ImGui.PopID();
        }
        if (controller.SelectedActorWorkspaceEntries.Count > 1 && room.LocalActors is { } localActors)
        {
            var selectedIds = controller.SelectedActorWorkspaceEntries.Select(actor => actor.Id).ToHashSet();
            var active = localActors.Where(actor => selectedIds.Contains(actor.Id) && !actor.Paused).Select(actor => actor.Id).ToArray();
            var paused = localActors.Where(actor => selectedIds.Contains(actor.Id) && actor.Paused).Select(actor => actor.Id).ToArray();
            if (active.Length != 0 && ImGui.SmallButton("暂停选中角色的共享")) relay.SetActorSharing(false, active);
            if (paused.Length != 0 && ImGui.SmallButton("恢复选中角色的共享")) relay.SetActorSharing(true, paused);
        }
        ImGui.TextUnformatted(UiText.T("共享物体", "Shared Objects", "共有オブジェクト"));
        foreach (var entry in room.SharedObjects ?? [])
        {
            ImGui.PushID(entry.Id);
            if (entry.Detail != null) ImGui.TextWrapped($"{entry.Name} · {entry.Detail}");
            else ImGui.TextUnformatted(entry.Local ? $"{entry.Name} · {ShareStatus(entry.Paused, entry.Published)}" : entry.Name);
            if (entry.Local && (entry.Detail == null || entry.Published))
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(entry.Paused ? "恢复" : "暂停")) relay.SetObjectSharing(entry.Id, entry.Paused);
            }
            ImGui.PopID();
        }
        bool others = room.ShowOthers;
        if (ImGui.Checkbox(UiText.T("显示其他成员角色", "Show Other Players", "他のメンバーのキャラクターを表示") + "###aaa_relay_show_peers", ref others))
            relay.SetShowOthers(others);
    }

    private void DrawRoomDetails(AaaMirrorRuntime relay, AaaMirrorRuntime.View room)
    {
        if (!room.HasRoom)
        {
            DrawRelayDiagnostics(relay, room);
            if (UiLayout.Header(UiText.T("联机显示名", "Room Display Name", "ルーム表示名"), initialOpen: false))
                DrawRoomAlias(relay);
            return;
        }
        if (!UiLayout.Header(UiText.T("高级设置", "Advanced Settings", "詳細設定"), initialOpen: false)) return;
        bool autoClean = UiLayout.Current.AutoRemoveDespawnedRoomActors;
        if (ImGui.Checkbox(UiText.T("自动清除已消失的 NPC／敌人镜像", "Remove Despawned NPC and Enemy Mirrors", "消滅した NPC・敵のミラーを自動削除") + "###aaa_relay_remove_despawned", ref autoClean))
        {
            UiLayout.Current.AutoRemoveDespawnedRoomActors = autoClean;
            relay.SetAutoRemoveDespawnedActors(autoClean);
        }
        DrawRoomFactions(relay, room);
        DrawRoomDirector(relay, room.Hosting);
        DrawRelayDiagnostics(relay, room);
    }

    private float roomDirectorSeek;

    private void DrawRoomDirector(AaaMirrorRuntime relay, bool hosting)
    {
        if (!UiLayout.Header(UiText.T("房间时间轴", "Room Timeline"), initialOpen: false)) return;
        var camera = relay.SharedCamera;
        if (hosting)
        {
            ImGui.BeginDisabled(!camera.CanPublish);
            if (ImGui.SmallButton(UiText.T("发布相机轨", "Publish Camera Track")))
                relay.RequestRoomCamera(publish: true, camera.Revision);
            ImGui.EndDisabled();
            ImGui.SameLine();
        }
        ImGui.BeginDisabled(!camera.CanImport);
        if (ImGui.SmallButton(UiText.T("载入房间相机轨", "Load Room Camera Track")))
            relay.RequestRoomCamera(publish: false, camera.Revision);
        ImGui.EndDisabled();
        if (camera.Status is { } cameraStatus) ImGui.TextWrapped(cameraStatus);
        var director = relay.DirectorSync;
        bool enabled = director.Enabled;
        if (ImGui.Checkbox(UiText.T("同步本机工程播放", "Synchronize local project playback"), ref enabled))
        {
            if (enabled) roomDirectorSeek = controller.DirectorCurrentTime;
            relay.FollowRoomDirector(enabled);
        }
        if (director.Status is { Length: > 0 } status) ImGui.TextWrapped(status);
        if (!director.Enabled) return;
        ImGui.TextDisabled($"{director.Position:F3} s");
        if (!hosting) return;
        ImGui.BeginDisabled(!director.CanSend);
        if (ImGui.SmallButton(UiText.T("播放", "Play") + "##room_director"))
            relay.SendRoomDirector(RoomDirectorOperation.Play);
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("暂停", "Pause") + "##room_director"))
            relay.SendRoomDirector(RoomDirectorOperation.Pause);
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("停止", "Stop") + "##room_director"))
            relay.SendRoomDirector(RoomDirectorOperation.Stop);
        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("##room_director_seek", ref roomDirectorSeek, 0, director.Duration, "%.3f s");
        if (ImGui.SmallButton(UiText.T("定位", "Seek") + "##room_director"))
            relay.SendRoomDirector(RoomDirectorOperation.Seek, roomDirectorSeek);
        ImGui.EndDisabled();
    }

    private static string ShareStatus(bool paused, bool published) => paused ? "已暂停" : published ? "共享中" : "等待同步";

    private static void DrawLocalMirrorControls(AaaStarRoomRuntime mirror, AaaStarRoomRuntime.View room,
        TimelineActorEntity? selected, bool relayActive)
    {
        ImGui.PushID("local_mirror_display");
        if (room.LocalPreview)
        {
            if (ImGui.Button(UiText.T("停止本地测试", "Stop local preview"))) mirror.Leave();
        }
        else
        {
            ImGui.BeginDisabled(relayActive || room.InRoom || room.Busy || selected == null || !mirror.ShutdownCompletion.IsCompleted);
            if (ImGui.Button(UiText.T("测试本地镜像", "Test local mirror")) && selected != null) mirror.PreviewLocal(selected);
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(relayActive || room.InRoom || room.Busy
                    ? UiText.T("退出当前房间后可开始本地测试。", "Leave the current room to start a local preview.")
                    : selected == null
                        ? UiText.T("请在左侧选中要测试的演员。", "Select an actor on the left to preview.")
                        : UiText.T("在选中演员的原位置显示自身镜像。", "Preview a mirror at the selected actor’s position."));
        }
        if (room.InRoom)
        {
            bool showOwn = room.ShowOwnPhantom;
            if (ImGui.Checkbox(UiText.T("显示自己的镜像", "Show my mirror"), ref showOwn)) mirror.SetShowOwnPhantom(showOwn);
        }
        DrawOwnMirrorDisplay(mirror);
        ImGui.PopID();
    }

    private void DrawLegacyActorMirror(TimelineActorEntity? selected)
    {
        if (window.ActorMirror is not { } mirror ||
            !UiLayout.Header(UiText.T("备用连接方式", "Alternate connection"), initialOpen: false)) return;
        var room = mirror.Snapshot;
        if (selected != null && controller.IsMirrorActorPinned(selected)) selected = null;
        ImGui.PushID("actor_mirror");
        try
        {
            if (!room.InRoom)
            {
                ImGui.BeginDisabled(room.Busy || mirrorDirectPort is < 1 or > 65535);
                if (ImGui.Button(UiText.T("创建房间", "Create room"))) mirror.CreateDirect(mirrorDirectPort, selected);
                DrawShareHint();
                ImGui.EndDisabled();
                if (mirrorDirectPort is < 1 or > 65535)
                    ImGui.TextWrapped(UiText.T("请在高级网络诊断中设置有效监听端口（1–65535）。",
                        "Set a valid listen port (1–65535) in Advanced Network Diagnostics."));
                ImGui.BeginDisabled(room.Busy);
                ImGui.InputTextWithHint("##mirror_invitation", UiText.T("粘贴好友邀请", "Paste a friend's invitation"),
                    ref mirrorInvite, 321);
                bool validInvite = AaaDirectInvitation.TryParse(mirrorInvite, out var invitation);
                ImGui.BeginDisabled(!validInvite);
                if (ImGui.Button(UiText.T("加入房间", "Join room"))) mirror.JoinDirect(invitation.Address, invitation.Code, selected);
                ImGui.EndDisabled();
                DrawShareHint();
                ImGui.EndDisabled();
                if (!validInvite && !string.IsNullOrWhiteSpace(mirrorInvite) && !room.Busy)
                    ImGui.TextWrapped(UiText.T("请粘贴完整的 AAA 邀请。", "Paste the complete AAA invitation."));
                if (room.Busy)
                {
                    ImGui.SameLine();
                    if (ImGui.SmallButton(UiText.T("取消", "Cancel"))) mirror.Leave();
                }
            }
            else
            {
                if (room.Hosting)
                {
                    if (room.RoomCode is { } code)
                    {
                        if (ImGui.Button(UiText.T("复制房间码", "Copy room code"))) CopyMirrorText(code, code);
                    }
                    else
                    {
                        ImGui.BeginDisabled(room.Busy);
                        if (ImGui.Button(UiText.T("更新房间码", "Refresh room code"))) mirror.RenewCode();
                        ImGui.EndDisabled();
                    }
                    ImGui.SameLine();
                }

                if (ImGui.SmallButton(room.Hosting ? UiText.T("关闭房间", "Close room") : UiText.T("退出房间", "Leave room")))
                {
                    mirrorCopiedRoomCode = null;
                    mirrorClipboardFallback = null;
                    mirror.Leave();
                }

                ImGui.BeginDisabled(room.Busy || !room.Sharing && selected == null);
                if (room.Sharing)
                {
                    string stop = room.SharedFrameAccepted ? UiText.T("停止分享", "Stop sharing") :
                        UiText.T("取消分享准备", "Cancel pending share");
                    if (ImGui.SmallButton(stop)) mirror.StopSharing();
                }
                else if (ImGui.SmallButton(UiText.T("分享选中演员", "Share selected actor")) && selected != null)
                    mirror.Share(selected);
                ImGui.EndDisabled();
                if (!room.Sharing && selected == null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(UiText.T("先在左侧角色列表添加并选中要分享的演员。",
                        "Add and select an actor in the list on the left."));

                if (room.Hosting && room.RoomCode is { } roomCode)
                    DrawMirrorInvitationOptions(room, roomCode);
            }
            ImGui.TextWrapped(room.Status);

            if (!room.LocalPreview && (!room.InRoom || room.Hosting) &&
                UiLayout.Header(UiText.T("高级网络诊断", "Advanced Network Diagnostics"), initialOpen: false))
                DrawMirrorConnectionSettings(mirror, room, selected);

            if (room.Hosting && room.Members.Length > 0 &&
                UiLayout.Header(UiText.T("房间成员", "Room members"), initialOpen: false))
                foreach (var member in room.Members)
                {
                    string id = member.Id.ToString("N");
                    ImGui.PushID(id);
                    string name = string.IsNullOrWhiteSpace(member.Name) ? UiText.T("成员", "Member") : member.Name;
                    ImGui.TextUnformatted($"{name} · {id[..6]}" +
                        (member.Connected ? "" : UiText.T("（已断开）", " (disconnected)")));
                    ImGui.SameLine();
                    ImGui.BeginDisabled(room.Busy);
                    if (ImGui.SmallButton(UiText.T("撤销", "Revoke"))) mirror.Revoke(member.Id);
                    ImGui.EndDisabled();
                    ImGui.PopID();
                }
        }
        finally { ImGui.PopID(); }

        void DrawShareHint()
        {
            if (selected != null && ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.T("连接成功后自动分享当前选中的演员。", "Shares the selected actor when connected."));
        }
    }

    private void DrawMirrorInvitationOptions(AaaStarRoomRuntime.View room, string code)
    {
        if (room.DirectPort is { } port)
        {
            ImGui.TextUnformatted(UiText.T($"正在监听 TCP {port}", $"Listening on TCP {port}"));
            string? address = string.IsNullOrWhiteSpace(mirrorShareAddress)
                ? AaaDirectInvitation.PublicCandidate(room.DirectAddresses) : mirrorShareAddress;
            if (address != null && AaaDirectInvitation.TryCreate(address, code, out var full))
            {
                if (ImGui.SmallButton(UiText.T("复制完整邀请", "Copy full invitation")))
                    CopyMirrorText(code, full.ToString());
                ImGui.TextWrapped(UiText.T("外网可达性尚未验证。可在高级网络诊断指定分享地址。",
                    "Internet reachability is unverified. You can set the share address in Advanced Network Diagnostics."));
            }
            else ImGui.TextWrapped(UiText.T("未找到可用于外网邀请的候选地址。跨网可在高级网络诊断填写可达地址。",
                "No internet invitation address was found. Set a reachable address in Advanced Network Diagnostics."));

            if (AaaDirectInvitation.LanCandidate(room.DirectAddresses) is { } lanAddress &&
                AaaDirectInvitation.TryCreate(lanAddress, code, out var lan))
            {
                if (ImGui.SmallButton(UiText.T("复制局域网邀请", "Copy LAN invitation")))
                    CopyMirrorText(code, lan.ToString());
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(UiText.T("供同一局域网内的玩家使用。", "For players on the same local network."));
            }
        }

        if (mirrorCopiedRoomCode != code) return;
        if (mirrorClipboardFallback is not { } fallback)
        {
            ImGui.TextDisabled(UiText.T("已复制。", "Copied."));
            return;
        }
        ImGui.TextWrapped(UiText.T("剪贴板未确认，请在下方选择文本并复制。",
            "Clipboard copy could not be confirmed. Select and copy the text below."));
        ImGui.InputText("##mirror_copy_fallback", ref fallback, 321, ImGuiInputTextFlags.ReadOnly | ImGuiInputTextFlags.AutoSelectAll);
    }

    private void CopyMirrorText(string code, string text)
    {
        ImGui.SetClipboardText(text);
        mirrorCopiedRoomCode = code;
        mirrorClipboardFallback = ImGui.GetClipboardText() == text ? null : text;
    }

    private static bool DrawOwnMirrorDisplay(AaaStarRoomRuntime mirror)
    {
        var preferences = UiLayout.Current;
        var display = preferences.OwnMirrorDisplay;
        float percent = display.Smoothing * 100f;
        var offset = display.Offset;
        bool changed = ImGui.SliderFloat(UiText.T("自身镜像平滑", "Own mirror smoothing"), ref percent,
            MirrorRootDisplay.MinSmoothing * 100f, MirrorRootDisplay.MaxSmoothing * 100f, "%.0f%%");
        changed |= ImGui.DragFloat3(UiText.T("镜像偏移 XYZ", "Mirror offset XYZ"), ref offset, .01f,
            -MirrorRootDisplay.OffsetLimit, MirrorRootDisplay.OffsetLimit, "%.3f");
        if (ImGui.SmallButton(UiText.T("重置镜像显示", "Reset mirror display")))
        {
            percent = 100f;
            offset = default;
            changed = true;
        }
        if (!changed) return false;
        preferences.OwnMirrorDisplay = new(percent / 100f, offset);
        mirror.SetOwnRootDisplay(preferences.OwnMirrorDisplay);
        return true;
    }

    private void DrawMirrorConnectionSettings(Mirror.AaaStarRoomRuntime mirror, Mirror.AaaStarRoomRuntime.View room,
        TimelineActorEntity? selected)
    {
        if (room.DirectPort == null)
        {
            ImGui.BeginDisabled(room.Busy);
            ImGui.SetNextItemWidth(96);
            ImGui.InputInt(UiText.T("监听端口", "Listen port"), ref mirrorDirectPort, 0);
            if (mirrorDirectPort is < 1 or > 65535)
                ImGui.TextWrapped(UiText.T("监听端口必须在 1–65535 之间。", "Choose a port from 1 to 65535."));
            else if (room.Hosting && ImGui.Button(UiText.T("启用此房间的直连", "Enable direct access to this room")))
                mirror.EnableDirect(mirrorDirectPort);
            ImGui.EndDisabled();
        }
        if (room.Hosting && room.DirectPort is { } port)
        {
            ImGui.InputTextWithHint("##mirror_share_address", UiText.T("指定分享地址（主机:端口）", "Override share address (host:port)"),
                ref mirrorShareAddress, 271);
            DrawMirrorListener(port, room.DirectAddresses, room.RoomCode);
        }
        if (!room.InRoom)
        {
            ImGui.BeginDisabled(room.Busy);
            ImGui.InputTextWithHint("##mirror_direct_address", UiText.T("房主地址（IP:端口）", "Host address (IP:port)"),
                ref mirrorDirectAddress, 271);
            ImGui.InputTextWithHint("##mirror_room_code", UiText.T("房间码", "Room code"), ref mirrorRoomCode, 40);
            ImGui.BeginDisabled(!AaaDirectInvitation.TryCreate(mirrorDirectAddress, mirrorRoomCode, out _));
            if (ImGui.SmallButton(UiText.T("用地址和房间码加入", "Join by address and code")))
                mirror.JoinDirect(mirrorDirectAddress, mirrorRoomCode, selected);
            ImGui.EndDisabled();
            ImGui.EndDisabled();
        }
        if (!room.Available)
            ImGui.TextWrapped(UiText.T("项目尚未配置自动配对。", "Project matchmaking is not configured."));
        else if (room.Hosting && room.DirectPort == null && room.RoomCode is { } matchmakingCode)
        {
            if (ImGui.SmallButton(UiText.T("复制自动配对码", "Copy matchmaking code")))
                ImGui.SetClipboardText(matchmakingCode);
        }
        else if (!room.InRoom)
        {
            ImGui.BeginDisabled(room.Busy);
            if (ImGui.Button(UiText.T("创建自动配对房间", "Create matchmaking room"))) mirror.Create(selected);
            ImGui.InputTextWithHint("##mirror_signal_code", UiText.T("输入好友的自动配对码", "Enter a matchmaking room code"),
                ref mirrorRoomCode, 40);
            ImGui.BeginDisabled(string.IsNullOrWhiteSpace(mirrorRoomCode));
            if (ImGui.Button(UiText.T("自动配对加入", "Join by matchmaking"))) mirror.Join(mirrorRoomCode, selected);
            ImGui.EndDisabled();
            ImGui.EndDisabled();
        }
    }

    private static void DrawMirrorListener(int port, string[] addresses, string? roomCode)
    {
        ImGui.TextUnformatted(UiText.T($"正在监听 TCP {port}", $"Listening on TCP {port}"));
        foreach (var address in addresses)
        {
            ImGui.PushID(address);
            if (roomCode != null && AaaDirectInvitation.TryCreate(address, roomCode, out var invitation))
            {
                if (ImGui.SmallButton(UiText.T("用此地址复制邀请", "Copy invitation for this address")))
                    ImGui.SetClipboardText(invitation.ToString());
                ImGui.SameLine();
            }
            ImGui.TextUnformatted(MirrorAddressScope(address));
            ImGui.TextWrapped(address);
            ImGui.PopID();
        }
        ImGui.TextWrapped(UiText.T("候选地址尚未验证可达性。跨网需要 TCP 信令和 UDP 直连。",
            "Address reachability is unverified. Cross-network play requires TCP signaling and a direct UDP path."));
    }

    private static string MirrorAddressScope(string address)
    {
        if (!IPEndPoint.TryParse(address, out var endpoint)) return UiText.T("本机地址", "Local address");
        var bytes = endpoint.Address.GetAddressBytes();
        if (endpoint.AddressFamily == AddressFamily.InterNetworkV6)
            return (bytes[0] & 0xe0) == 0x20 ? UiText.T("全球单播 IPv6", "Global unicast IPv6") :
                UiText.T("本地 IPv6", "Local IPv6");
        bool local = bytes[0] is 10 or 127 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 169 && bytes[1] == 254 ||
            bytes[0] == 100 && bytes[1] is >= 64 and <= 127;
        return local ? UiText.T("本地 IPv4", "Local IPv4") : UiText.T("IPv4 候选", "IPv4 candidate");
    }
}
