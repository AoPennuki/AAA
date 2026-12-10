#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime(TimelineController editor, IPluginLog log, Func<string?>? playerName = null,
    Func<ushort,bool>? hasAnimation = null, Func<ActorBinding?>? localPlayer = null, Func<SceneObjectEntry, bool>? hasSceneResource = null,
    TimeProvider? captureClock = null, Uri? fixtureRelay = null)
{
    internal sealed record View(bool RelayAvailable, bool HasRoom, bool Busy, bool Hosting,
        string? Invitation, string Status, NetworkRoster Roster, Guid MemberId, Guid? PlayerRole = null, bool ShowPreview = false, bool ShowOthers = true,
        LocalShareView[]? LocalActors = null, SharedObjectView[]? SharedObjects = null, ReceiveView? Receive = null,
        int ActorTrackCount = 0, bool NativeCarriers = false, FactionView? Factions = null,
        RoomDutyOffer? DutyOffer = null, bool DutyViewReady = false,
        RoomAreaOffer? AreaOffer = null, RoomAreaOffer[]? ActorAreas = null);

    internal string MemberDisplayName(NetworkMember member)
    {
        if (member.Id == room?.Member.Id)
        {
            if (editor.RoomPlayerDisplayAlias is { } alias) return alias;
            if (editor.LocalMirrorPlayerSource?.Binding.Name is { Length: > 0 } own) return own;
        }
        if (room != null)
        {
            foreach (var role in room.Receiver.View.Actors.Values)
                if (role.Profile.OwnerId == member.Id && role.Profile.Data.TryGetProperty("localPlayer", out var player) &&
                    player.ValueKind == System.Text.Json.JsonValueKind.True &&
                    role.Profile.Data.TryGetProperty("displayName", out var name) &&
                    name.GetString() is { Length: > 0 } displayed) return displayed;
        }
        return member.Name;
    }
    internal sealed record LocalShareView(string Id, string Name, bool Paused, bool Published);
    internal readonly record struct NativeRoleLabel(string Number, MirrorNativeActorKind Kind);

    internal NativeRoleLabel? ReadNativeRoleLabel(Guid role)
    {
        if (room?.Receiver.View.Actors.TryGetValue(role, out var entry) != true ||
            !entry.Profile.Data.TryGetProperty("nativeKind", out var value) ||
            value.ValueKind != System.Text.Json.JsonValueKind.Number || !value.TryGetInt32(out int kind) ||
            kind is < (int)MirrorNativeActorKind.Player or > (int)MirrorNativeActorKind.Hostile) return null;
        string key = role.ToString("N").ToUpperInvariant();
        int length = 8;
        while (length < key.Length && room.Receiver.View.Actors.Keys.Any(other => other != role &&
            other.ToString("N").StartsWith(key[..length], StringComparison.OrdinalIgnoreCase))) length += 4;
        return new(key[..length], (MirrorNativeActorKind)kind);
    }

    internal bool SharesAssemblyGroups => room?.SupportsSceneAssemblies == true;
    internal sealed record SharedObjectView(string Id, string Name, bool Local, bool Paused = false, bool Published = true, string? Detail = null);
    internal sealed record ReceiveView(int Announced, int Subscribed, int Showing, bool CanSpawn,
        MirrorLayoutReadiness LayoutReadiness, string? WaitReason);
    private static readonly NetworkRoster Empty = new([], []);
    private readonly Uri? relay = fixtureRelay ?? ReadRelay();
    internal string? DefaultRoomCode { get; } = ReadDefaultRoomCode();
    private readonly ConcurrentQueue<Action> commands = new();
    private readonly Dictionary<Guid, TimelineActorEntity> actors = [];
    private readonly HashSet<Guid> writing = [];
    private readonly HashSet<Guid> localRoleIds = [];
    private readonly Dictionary<TimelineActorEntity, Guid> stableLocalRoles = [];
    private readonly HashSet<string> pausedActors = new(StringComparer.Ordinal);
    private long nextActorScan;
    private string? observationLayout;
    private readonly Dictionary<Guid, string> rigs = [];
    private readonly HashSet<Guid> listed = [];
    private readonly Dictionary<Guid, TimelineActorEntity> previews = [];
    private readonly Dictionary<Guid, long> nextImport = [];
    private Guid? playerRole;
    private bool showPreview;
    private MirrorRootDisplay previewDisplay = MirrorRootDisplay.Default;
    private bool showOthers = true;
    private readonly Dictionary<Guid, string> nativeSharingLayouts = [];
    private bool autoRemoveDespawnedActors = true;
    private readonly Dictionary<Guid, TimelineActorEntity> nearbyEnemies = [];
    private string? nearbyEnemyLayout;

    private void UpdateNearbyEnemies(string? layout)
    {
        if (nearbyEnemyLayout != layout)
        {
            foreach (var role in nearbyEnemies.Keys.ToArray()) RetireNearbyEnemy(role);
            nearbyEnemyLayout = layout;
        }
        if (layout == null) return;

        var observed = editor.ReadNearbyRoomEnemies()
            .Where(binding => !editor.ActorWorkspaceEntries.Any(actor => TimelineController.SameRoomModel(actor.Binding, binding)))
            .ToArray();
        foreach (var (role, actor) in nearbyEnemies.ToArray())
            if (!observed.Any(binding => TimelineController.SameRoomModel(actor.Binding, binding)) &&
                !editor.IsReloadingNearbyEnemy(actor.Binding))
                RetireNearbyEnemy(role);

        int available = Math.Min(24 - nearbyEnemies.Count,
            TransportSocket.StandardActorRecords - 1 - roster.Roles.Select(role => role.Id).Concat(writing).Distinct().Count());
        foreach (var binding in observed)
        {
            if (available <= 0) break;
            if (nearbyEnemies.Values.Any(actor => TimelineController.SameRoomModel(actor.Binding, binding)) ||
                !editor.CanReadDutyRoomModel(binding)) continue;
            var actor = new TimelineActorEntity(binding.Name) { Binding = binding };
            var role = Guid.NewGuid();
            editor.SetNearbyRoomSource(actor, true);
            if (!StartWriting(role, actor))
            {
                editor.SetNearbyRoomSource(actor, false);
                continue;
            }
            actors.Add(role, actor);
            nearbyEnemies.Add(role, actor);
            available--;
        }
    }

    private void RetireNearbyEnemy(Guid role)
    {
        if (nearbyEnemies.Remove(role, out var actor)) editor.SetNearbyRoomSource(actor, false);
        nativeSharingLayouts.Remove(role);
        RetireDutyPublication(role);
    }
    internal void SetAutoRemoveDespawnedActors(bool enabled) => commands.Enqueue(() =>
    {
        autoRemoveDespawnedActors = enabled;
        if (room != null) room.Receiver.AutoRemoveDespawnedActors = enabled;
    });

    private void RemoveDespawnedNativeActors(string layout)
    {
        foreach (var role in writing.ToArray())
        {
            if (role == playerRole || dutyPublications.ContainsKey(role) || nearbyEnemies.ContainsKey(role) || !actors.TryGetValue(role, out var actor) ||
                editor.OwnsMirrorVirtualActor(actor) || actor.Binding.ObjectKind is not ("BattleNpc" or "EventNpc")) continue;
            if (editor.IsNativeRoomSourcePresent(actor.Binding))
            {
                nativeSharingLayouts[role] = layout;
                continue;
            }
            if (!nativeSharingLayouts.ContainsKey(role)) continue;
            nativeSharingLayouts.Remove(role);
            writing.Remove(role);
            stableLocalRoles.Remove(actor);
            actors.Remove(role);
            rigs.Remove(role);
            ForgetPublishedActorTracks(role);
            Observe(autoRemoveDespawnedActors ? room!.DeletePublishedActor(role) : room!.StopPublishingAsync(role));
        }
    }
    private string? actorNotice;
    private string? importNotice;
    private string? lastPlayerIssue;
    private long nextPlayerIssueLog;
    private ReceiveView? receive;
    private long nextReceiveIssueLog;
    internal (long Sent, long Accepted) ReadPlayerLiveCounts() =>
        playerRole is { } id && room != null ? room.ReadLiveCounts(id) : default;
    internal MirrorState? ReadReceivedActor(Guid role) => room?.Receiver.View.Actors.GetValueOrDefault(role)?.State;
    internal void SetPreview(bool enabled, MirrorRootDisplay display) => commands.Enqueue(() =>
    {
        showPreview = enabled;
        previewDisplay = display;
    });
    internal void SetShowOthers(bool enabled) => commands.Enqueue(() => showOthers = enabled);
    private void EnsureLocalPlayer()
    {
        if (localPlayer == null) return;
        var currentBinding = localPlayer();
        editor.LocalMirrorPlayerPending = currentBinding == null;
        if (currentBinding is not { } binding) return;
        var source = editor.FindMirrorPlayerWorkspaceSource(binding);
        if (editor.LocalMirrorPlayerSource is not { } current)
            editor.LocalMirrorPlayerSource = source ?? new(binding.Name) { Binding = binding };
        else if (!ReferenceEquals(current, source))
        {
            if (source != null) editor.LocalMirrorPlayerSource = source;
            else if (editor.ActorWorkspaceEntries.Contains(current))
                editor.LocalMirrorPlayerSource = new(binding.Name) { Binding = binding };
            else current.Binding = binding;
        }
        var next = editor.LocalMirrorPlayerSource!;
        if (playerRole is { } id)
        {
            if (actors.TryGetValue(id, out var active) && active != next)
            {
                Observe(room!.YieldControl(id));
                actors.Remove(id);
                writing.Remove(id);
            }
        }
        else playerRole = Guid.NewGuid();

        if (!actors.ContainsKey(playerRole.Value) && StartWriting(playerRole.Value, next))
            actors[playerRole.Value] = next;
    }

    private CancellationTokenSource? stop;
    private Task<(AaaMirrorRoomSession Room, string Code)>? opening;
    private Task? closing;
    internal Task ShutdownCompletion => closing ?? Task.CompletedTask;
    private AaaMirrorRoomSession? room;
    private string? invitation;
    private NetworkRoster roster = Empty;
    private Task<(NetworkRoster Roster, string? SubscriptionIssue)>? polling;
    private long nextPoll;
    private long nextRigCheck;
    private string status = "";
    private View? view;
    internal View Snapshot => Volatile.Read(ref view) ?? new(relay != null, false, false, false, null,
        relay == null ? "正式服务器地址尚未配置" : "", Empty, Guid.Empty);
    internal bool NeedsLayout => room != null || opening != null || !commands.IsEmpty;
    internal void Create() => commands.Enqueue(() => Start(null));
    internal static bool IsRoomCode(string text) => NetworkRoomCode.TryNormalize(text, out _) ||
        MirrorActorInvite.TryParse(text, out _);
    internal static string EffectiveRoomCode(string input, string? defaultCode) =>
        string.IsNullOrWhiteSpace(input) ? defaultCode ?? "" : input.Trim();

    internal void Join(string text) => commands.Enqueue(() =>
    {
        string code = EffectiveRoomCode(text, DefaultRoomCode);
        if (IsRoomCode(code)) Start(code);
        else status = "房间码无效";
    });

    private void Start(string? invite)
    {
        if (relay == null || room != null || opening != null || closing is { IsCompleted: false }) return;
        stop = new();
        var name = editor.RoomPlayerDisplayAlias ?? playerName?.Invoke();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64 || name.Any(char.IsControl)) name = "成员-" + Guid.NewGuid().ToString("N")[..6];
        opening = OpenAsync(invite, name, stop.Token);
        status = "正在连接";
    }

    private async Task<(AaaMirrorRoomSession, string)> OpenAsync(string? invite, string name, CancellationToken token)
    {
        if (invite != null)
        {
            MirrorRoomMember? member;
            if (MirrorActorInvite.TryParse(invite, out var longCode))
            {
                member = new(relay!, longCode.RoomCode, name);
                if (!await member.EnterNetworkRoomAsync(longCode, token)) member = null;
            }
            else member = await MirrorRoomMember.JoinShortCodeAsync(relay!, invite, name, token);
            if (member == null) throw new InvalidOperationException("房间码无效或房间已关闭");
            try { return (await AaaMirrorRoomSession.OpenMemberAsync(editor, member, hasAnimation, clock: captureClock, cancellation: token), invite); }
            catch
            {
                try { await member.LeaveAsync(); }
                catch (Exception cleanup) { log.Debug("AAA room cleanup failed. ErrorType={Type}", cleanup.GetType().Name); }
                throw;
            }
        }
        var host = await AaaMirrorRoomSession.OpenHostAsync(editor, relay!, hasAnimation, clock: captureClock, cancellation: token);
        try { return (host, (await host.Member.OpenNetworkRoomAsync(token, keepPlacedObjects: true)).DisplayCode); }
        catch
        {
            try { await host.DisposeAsync(); }
            catch (Exception cleanup) { log.Debug("AAA room cleanup failed. ErrorType={Type}", cleanup.GetType().Name); }
            throw;
        }
    }

    private IEnumerable<TimelineActorEntity> LocalShareActors()
    {
        foreach (var actor in editor.ActorWorkspaceEntries)
        {
            if (editor.LocalMirrorPlayerSource is { } me && TimelineController.SameRoomModel(me.Binding, actor.Binding) ||
                editor.IsRetainedRoomActor(actor) || editor.IsMirrorActorPinned(actor)) continue;
            if (editor.ClassifyLocalRoomNpc(actor.Binding) != MirrorNativeActorKind.None ||
                !editor.IsTransientRoomActor(actor) && !editor.OwnsNativeRoomEntity(actor.Binding) &&
                (editor.OwnsMirrorVirtualActor(actor) || editor.IsObservableRoomModel(actor.Binding)))
                yield return actor;
        }
    }

    private void DiscoverLocalActors()
    {
        foreach (var (old, role) in stableLocalRoles.Where(entry => !editor.HasMirrorSource(entry.Key)).ToArray())
        {
            if (writing.Contains(role)) RetireDutyPublication(role);
            stableLocalRoles.Remove(old);
        }
        var registered = actors.Where(item => writing.Contains(item.Key)).Select(item => item.Value).ToHashSet();
        foreach (var actor in LocalShareActors())
        {
            if (registered.Contains(actor) || pausedActors.Contains(actor.Id)) continue;
            if (!stableLocalRoles.TryGetValue(actor, out var role)) stableLocalRoles.Add(actor, role = Guid.NewGuid());
            if (StartWriting(role, actor)) actors.Add(role, actor);
        }
    }

    private LocalShareView[] ActorSnapshot()
    {
        if (room == null) return [];
        var published = roster.Roles.Select(role => role.Id).ToHashSet();
        var byActor = actors.Where(item => item.Key != playerRole && writing.Contains(item.Key))
            .ToDictionary(item => item.Value.Id, item => item.Key, StringComparer.Ordinal);
        return LocalShareActors().Select(actor => new LocalShareView(actor.Id, actor.DisplayName,
            pausedActors.Contains(actor.Id), byActor.TryGetValue(actor.Id, out var id) && published.Contains(id))).ToArray();
    }

    private bool StartWriting(Guid id, TimelineActorEntity actor)
    {
        if (!room!.TryPublishActor(id, actor, "without-pose", [], editableRoot: id != playerRole && editor.OwnsMirrorVirtualActor(actor), bufferedLive: true)) return false;
        writing.Add(id);
        localRoleIds.Add(id);
        rigs.Remove(id);
        return true;
    }

    internal void SetActorSharing(bool enabled, params string[] ids) => commands.Enqueue(() =>
    {
        if (room == null) return;
        foreach (var actor in LocalShareActors().Where(actor => ids.Contains(actor.Id)).ToArray())
        {
            if (enabled)
            {
                pausedActors.Remove(actor.Id);
                nextActorScan = 0;
                continue;
            }
            pausedActors.Add(actor.Id);
            foreach (var (role, _) in actors.Where(item => item.Key != playerRole &&
                         ReferenceEquals(item.Value, actor) && writing.Contains(item.Key)).ToArray())
            {
                writing.Remove(role);
                RemovePreview(role);
                ForgetPublishedActorTracks(role);
                Observe(room.StopPublishingAsync(role));
                actors.Remove(role);
                rigs.Remove(role);
            }
        }
    });

    internal void Leave() => commands.Enqueue(() => Close("已退出房间"));

    internal void Advance(string? layout, Func<TimelineActorEntity, bool> poseMode,
        MirrorLayoutReadiness layoutReadiness = MirrorLayoutReadiness.NotRead, MirrorDutyScene? duty = null,
        MirrorDutyLayout? dutyViewingLayout = null, RoomAreaOffer? followedArea = null)
    {
        string? publishLayout = layout;
        bool dutyViewReady = false;
        if (editor.HasWaitingRoomPlacements)
            editor.UpdateRetainedPlacements(layout, hasSceneResource ?? AaaMirrorRoomSession.HasRoomSceneResource);
        if (!NeedsLayout && closing == null && view != null) return;
        while (commands.TryDequeue(out var command)) command();
        if (closing is { IsCompleted: true }) { Observe(closing); closing = null; }
        if (opening is { IsCompleted: true } opened)
        {
            opening = null;
            if (!opened.IsCompletedSuccessfully)
            {
                var error = opened.Exception?.GetBaseException();
                log.Warning("AAA room open failed. Kind={Kind}; ErrorType={ErrorType}",
                    (error as MirrorRelayFailure)?.Kind, error?.GetType().Name ?? "Canceled");
                Close(Failure(opened));
            }
            else
            {
                (room, invitation) = opened.Result;
                status = "已连接";
                room.Receiver.KeepRemoteActors = true;
                room.Receiver.AutoRemoveDespawnedActors = autoRemoveDespawnedActors;
                if (hasSceneResource == null) room.EnableRoomScene();
                else room.EnableSharedScene(hasSceneResource);
                OpenLiveObjectRoom(room);
                editor.NotifyRoomActorDeletion = actor =>
                {
                    if (!editor.OwnsMirrorVirtualActor(actor)) return;
                    var activeRoom = room;
                    commands.Enqueue(() =>
                    {
                        if (activeRoom == null || room != activeRoom ||
                            !stableLocalRoles.TryGetValue(actor, out var role) || !writing.Remove(role)) return;
                        ForgetPublishedActorTracks(role);
                        actors.Remove(role);
                        rigs.Remove(role);
                        Observe(activeRoom.DeletePublishedActor(role));
                    });
                };
                room.ApplyRemoteRootEditsBeforeCapture = AdvanceRootEdits;
            }
        }
        if (room != null)
        {
            var hostArea = ReadRoomAreaOffer();
            var followed = followedArea is { } clicked && ReadRoomActorArea(clicked.Role) is { } targetArea &&
                clicked.SameArea(targetArea) ? targetArea : (RoomAreaOffer?)null;
            // All ordinary room clients use the same compatibility check. An HY copy
            // can omit the CFC ID, but the resource, territory, type and filter must match.
            publishLayout = hostArea?.MatchLoadedLayout(layout) ?? followed?.MatchLoadedLayout(layout) ?? layout;
            var sourceDuty = dutyViewingLayout.HasValue && followedArea is { } area &&
                ReadRoomDutyOffer() is { } offer && area.MatchesDuty(offer) ? offer : (RoomDutyOffer?)null;
            var viewing = sourceDuty.HasValue ? dutyViewingLayout : null;
            var relayTime = DateTimeOffset.UtcNow;
            room.PrepareDutyScene(relayTime, viewing.HasValue);
            string? receiveLayout = publishLayout;
            string? spectatorLayout = viewing.HasValue ? ReadDutyReceiveLayout(layout, viewing) : null;
            dutyViewReady = spectatorLayout != null && room.Receiver.View.Revision.HasValue;
            if (publishLayout != null) EnsureLocalPlayer();
            if (observationLayout != layout)
            {
                observationLayout = layout;
                nextActorScan = 0;
            }
            if (publishLayout != null) RemoveDespawnedNativeActors(publishLayout);
            UpdateDutyScene(layout, duty, layoutReadiness);
            if (polling is { IsCompleted: true } polled)
            {
                polling = null;
                if (polled.IsCompletedSuccessfully)
                {
                    roster = polled.Result.Roster;
                    status = polled.Result.SubscriptionIssue ?? "已连接";
                }
                else status = Failure(polled);
            }
            long now = Environment.TickCount64;
            if (publishLayout != null && now >= nextActorScan)
            {
                nextActorScan = now + 150;
                DiscoverLocalActors();
                if (dutyScene is { } scene && room.Host != null)
                {
                    UpdateNearbyEnemies(null);
                    DiscoverDutyActors(scene, publishLayout);
                }
                else UpdateNearbyEnemies(room.Host != null ? publishLayout : null);
            }
            else if (publishLayout == null || dutyScene.HasValue) UpdateNearbyEnemies(null);
            if (polling == null && now >= nextPoll)
            {
                nextPoll = now + 750;
                polling = PollAsync(room, stop!.Token);
            }
            importNotice = null;
            AdvanceDirectorSync(room, publishLayout, now);
            AdvanceDirectorActors(room, publishLayout);
            UpdateDutyViewingBindings(viewing, spectatorLayout);
            string? projectionLayout = ResolveDutyProjection(spectatorLayout, sourceDuty);
            (Guid Role, AaaDutyEffects Snapshot)? hostEffects = room.Host != null && playerRole is { } hostRole &&
                ReadPublishedDutyEffects(publishLayout, now) is { } snapshot ? (hostRole, snapshot) : null;
            room.PublishedDutyEffects = hostEffects;
            string? acceptProjection = AllowLegacyDutyProjection && !hideDutySpectators && hostEffects is { Snapshot.Content: > 0 } hostDuty
                ? DutyProjectionLayout.Create(hostDuty.Role, layout, hostDuty.Snapshot.Visit,
                    hostDuty.Snapshot.LayerSelection?.Key ?? 0)
                : null;
            SyncBindings(receiveLayout, publishLayout, acceptProjection, viewing.HasValue || duty.HasValue);
            if (now >= nextRigCheck && publishLayout != null)
            {
                nextRigCheck = now + 600;
                foreach (var id in writing)
                {
                    var actor = actors[id];
                    if (editor.HasAuthoredPoseEdits(actor) && editor.ReadMirrorRig(actor) is { } rig &&
                        rigs.GetValueOrDefault(id) != rig.Id && room.SetPublishedRig(id, rig.Id, rig.Bones)) rigs[id] = rig.Id;
                }
            }
            var playback = room.Advance(relayTime, publishLayout, receiveLayout,
                actor => poseMode(actor) || editor.HasAuthoredPoseEdits(actor), acceptProjection,
                projectionLayout != null && playerRole is { } projecting ? (projecting, projectionLayout) : null);
            AdvanceRoomFactions(room, receiveLayout != null);
            var dutyPlayback = receiveLayout != null && room.ReadHostDutyEffects() is { } buffered &&
                buffered.Layout == receiveLayout ? buffered : null;
            bool canApplySceneVfx = layout != null && layoutReadiness != MirrorLayoutReadiness.FestivalTransition;
            ApplyRoomDutyVfx?.Invoke(canApplySceneVfx ? layout : null, canApplySceneVfx ? dutyPlayback : null);
            if (viewing.HasValue && layoutReadiness != MirrorLayoutReadiness.FestivalTransition)
                ApplyRoomDutyEffects?.Invoke(layout, dutyPlayback);
            CaptureNetworkDiagnostics(room, playback, now);
            ReportPlayerPipeline(layout, layoutReadiness, playback, now);
            bool readInitialHostWorld = hostArea?.MatchLoadedLayout(layout) is { } hostLayout &&
                hostLayout == publishLayout;
            bool seedingHostWorld = AdvanceRoomWorld(room, publishLayout, now, readInitialHostWorld);
            AdvanceRoomSky(room, publishLayout, now, followHost: seedingHostWorld);
            if (layoutReadiness != MirrorLayoutReadiness.FestivalTransition)
                UpdateRoomDutyPhase(layout, viewing.HasValue ? dutyPlayback : null);
            AdvanceObjects(publishLayout);
            AdvanceActorTracks(publishLayout, now);
            AdvanceRoomCamera(room, publishLayout);
            if (room.Receiver.Completion.IsCompleted || room.Fault != null) Close("连接已断开");
        }
        if (room != null && Environment.TickCount64 >= nextCueLossLog)
        {
            nextCueLossLog = Environment.TickCount64 + 5000;
            long missing = room.ReadPublisherQueues().CueLoss;
            if (missing > reportedCueLoss)
                log.Warning("AAA room visual events not delivered: {Count}. Actor state publishing continues.", missing - reportedCueLoss);
            reportedCueLoss = missing;
        }
        else if (room == null) reportedCueLoss = 0;
        var current = new View(relay != null, room != null, opening != null || closing != null, room?.Host != null,
            invitation, relay == null ? "正式服务器地址尚未配置" : importNotice ?? actorNotice ?? status, roster, room?.Member.Id ?? Guid.Empty, playerRole, showPreview, showOthers,
            ActorSnapshot(), ObjectSnapshot(), receive, ReceivedActorTrackCount, room?.Receiver.UsesNativeCarriers == true,
            roster.RoomFactions ? new(factions, factionWrite != null || factionRevision < waitForFactionRevision, factionStatus) : null,
            ReadRoomDutyOffer(), dutyViewReady && room != null, ReadRoomAreaOffer(),
            room == null ? null : roster.Roles.Select(role => ReadRoomActorArea(role.Id)).OfType<RoomAreaOffer>().ToArray());
        if (current != view) Volatile.Write(ref view, current);
    }

    private void ReportPlayerPipeline(string? layout, MirrorLayoutReadiness layoutReadiness,
        IReadOnlyDictionary<Guid, MirrorActorPlaybackStatus> playback, long now)
    {
        string? issue = null;
        if (localPlayer != null && layout != null &&
            (playerRole is not { } ownRole || room!.ReadPublicationStatus(ownRole) == null))
            issue = "本地玩家 · 等待采集绑定";
        else if (playerRole is { } id && room!.ReadPublicationStatus(id) is { } publication &&
            (publication.Fault != null || publication.Receipt?.Accepted != true))
            issue = $"本地玩家 · {publication.Progress}/{publication.ReadStatus}";
        int announced = 0, subscribed = 0, showing = 0;
        foreach (var role in roster.Roles)
        {
            if (localRoleIds.Contains(role.Id)) continue;
            announced++;
            if (room!.Receiver.View.Actors.ContainsKey(role.Id)) subscribed++;
            if (!showOthers) continue;
            if (directorAliases.ContainsKey(role.Id)) showing++;
            else if (!playback.TryGetValue(role.Id, out var state))
                importNotice ??= role.Name + " · 等待订阅数据";
            else if (state == MirrorActorPlaybackStatus.Current) showing++;
            else if (importNotice == null)
                importNotice = role.Name + " · " + state;
        }
        bool canSpawn = room!.Receiver.UsesNativeCarriers
            ? editor.LocalRoomEntities?.CanUseNativeRoomBackend == true : editor.CanSpawnVirtualActor;
        var receiveIssue = !showOthers ? "本地关闭了其他成员显示" :
            layout == null ? "本机尚未读到可接收演员的地图" :
            importNotice ?? (!canSpawn && announced > showing ? (room.Receiver.UsesNativeCarriers
                ? editor.LocalRoomEntities?.CreationStatus ?? "本机当前无法创建原生载体" : "本机当前无法创建虚拟角色") :
            (roster.Members.Length > 1 && announced == 0
                ? "已收到成员列表，其他成员还没有发布演员" : null));
        var snapshot = new ReceiveView(announced, subscribed, showing, canSpawn, layoutReadiness, receiveIssue);
        if (snapshot != receive || receiveIssue != null && now >= nextReceiveIssueLog)
        {
            log.Information("AAA WSS receive {Stage}; members={Members}, announced={Announced}, subscribed={Subscribed}, showing={Showing}, canSpawn={CanSpawn}, layoutReadiness={Readiness}, layout={Layout}",
                receiveIssue ?? "接收就绪", roster.Members.Length, announced, subscribed, showing, canSpawn, layoutReadiness, layout);
            receive = snapshot;
            nextReceiveIssueLog = now + 5000;
        }
        if (issue == null) { lastPlayerIssue = null; return; }
        importNotice ??= issue;
        if (issue != lastPlayerIssue || now >= nextPlayerIssueLog)
        {
            log.Information("AAA WSS actor pipeline {Stage}", issue);
            lastPlayerIssue = issue;
            nextPlayerIssueLog = now + 5000;
        }
    }

    private static async Task<(NetworkRoster, string?)> PollAsync(AaaMirrorRoomSession session, CancellationToken token)
    {
        var result = await session.Member.ReadRosterAsync(token).ConfigureAwait(false);
        if (result.Roles.All(role => session.Receiver.View.Actors.ContainsKey(role.Id))) return (result, null);
        try
        {
            // The roster grants visibility. Ask for the grants still available at subscription
            // time so a departed role cannot reject the full list of remaining actors.
            var grants = await session.Receiver.FollowApprovedRolesAsync(previous: null, cancellation: token).ConfigureAwait(false);
            return (result, grants == null ? "演员订阅暂未建立，正在重试" : null);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or
            System.Net.WebSockets.WebSocketException or System.Text.Json.JsonException or OperationCanceledException)
        {
            return (result, "演员订阅暂未建立，正在重试");
        }
    }

    private void SyncBindings(string? layout, string? localLayout, string? acceptProjection, bool specialDuty)
    {
        var session = room!;
        var dutyAliases = session.Receiver.UpdateDutyPlayerAliases(specialDuty ? layout : null);
        foreach (var duplicate in dutyAliases.Keys)
        {
            if (writing.Contains(duplicate)) continue;
            RemoveRemoteActor(duplicate);
            nextImport.Remove(duplicate);
            lastImportNotice.Remove(duplicate);
        }
        foreach (var role in roster.Roles)
        {
            if (dutyAliases.ContainsKey(role.Id)) continue;
            if (listed.Add(role.Id) && actors.ContainsKey(role.Id)) actorNotice = null;
            bool localWriter = writing.Contains(role.Id);
            string? roleLayout = layout;
            if (!localWriter && session.Receiver.View.Actors.TryGetValue(role.Id, out var projected) &&
                AaaMirrorActorReceiver.IsDutyProjection(projected.Profile))
            {
                roleLayout = acceptProjection;
                if (roleLayout == null || projected.Profile.Data.GetProperty("layoutId").GetString() != roleLayout ||
                    projected.Profile.OwnerId is null || projected.Profile.OwnerId == Guid.Empty ||
                    projected.State is not { ReceivedAtMs: double received } ||
                    MirrorMotionBuffer.MonotonicMilliseconds() - received > 3_000)
                {
                    RemoveRemoteActor(role.Id);
                    nextImport.Remove(role.Id);
                    lastImportNotice.Remove(role.Id);
                    continue;
                }
            }
            if (!localWriter && actors.TryGetValue(role.Id, out var existing) &&
                session.Receiver.View.Actors.TryGetValue(role.Id, out var state))
            {
                if (state.Profile.Data.GetProperty("layoutId").GetString() != roleLayout)
                {
                    RemoveRemoteActor(role.Id);
                    nextImport.Remove(role.Id);
                    importNotice = existing.DisplayName + " · 等待匹配地图";
                    continue;
                }
                if (!session.Receiver.MatchesCarrierMode(state.Profile, existing))
                {
                    RemoveRemoteActor(role.Id);
                    nextImport.Remove(role.Id);
                }
            }
            if (!localWriter && (localRoleIds.Contains(role.Id) || !showOthers))
            {
                RemoveRemoteActor(role.Id);
                continue;
            }
            if (!localWriter && session.Receiver.View.Actors.TryGetValue(role.Id, out var dutyRemote) &&
                AaaMirrorActorReceiver.ReadDutyIdentity(dutyRemote.Profile.Data) is { } dutyIdentity)
            {
                bool matchingLayout = layout != null && AaaMirrorActorReceiver.MatchesDutyLayout(dutyRemote.Profile, layout);
                if (dutyIdentity.Environment && (!specialDuty || dutyRemote.Profile.OwnerId != Guid.Empty || !matchingLayout) ||
                    specialDuty && session.Receiver.ResolveExistingDutyActor(dutyRemote.Profile, layout) != null)
                {
                    RemoveRemoteActor(role.Id);
                    nextImport.Remove(role.Id);
                    lastImportNotice.Remove(role.Id);
                    continue;
                }
            }
            if (directorAliases.ContainsKey(role.Id))
            {
                RemoveRemoteActor(role.Id);
                nextImport.Remove(role.Id);
                lastImportNotice.Remove(role.Id);
                continue;
            }
            bool previewPlayer = localWriter && showPreview && role.Id == playerRole;
            if (!previewPlayer) RemovePreview(role.Id);
            // Zoning tears down the native object while the editor row and its reservation can survive.
            if (layout != null && !localWriter && actors.TryGetValue(role.Id, out var stale) &&
                (!editor.ActorWorkspaceEntries.Contains(stale) ||
                    !editor.OwnsMirrorVirtualActor(stale) && !editor.OwnsNativeRoomEntity(stale.Binding) &&
                    editor.LocalRoomEntities?.TracksRemotePresentation(stale.Binding) != true))
            {
                RemoveRemoteActor(role.Id);
                nextImport[role.Id] = Environment.TickCount64 + 750;
            }

            if (!actors.TryGetValue(role.Id, out var actor))
            {
                if (!session.IsDutyActorDue(role.Id, roleLayout)) continue;
                if (Environment.TickCount64 < nextImport.GetValueOrDefault(role.Id))
                {
                    importNotice = lastImportNotice.GetValueOrDefault(role.Id);
                    continue;
                }
                nextImport[role.Id] = Environment.TickCount64 + 750;
                var result = session.Receiver.ImportApprovedRoles([role.Id], roleLayout,
                    a => editor.ReadMirrorRigIdentity(a) ?? "", preferredActor: null, transient: true)[0];
                actor = result.Actor;
                if (actor == null)
                {
                    var reason = result.Status switch
                    {
                        AaaMirrorImportStatus.WaitingForLayout => "等待该成员的地图和阶段与本机匹配",
                        AaaMirrorImportStatus.AppearanceUnavailable => "等待可读取的演员外观",
                        AaaMirrorImportStatus.CreationFailed => editor.ActorSpawnStatus,
                        AaaMirrorImportStatus.NativeBackendUnavailable => result.Detail ?? "原生联机后端不可用",
                        AaaMirrorImportStatus.SavedActorUnavailable => "已保存的演员绑定不可用",
                        _ => "正在接收演员资料"
                    };
                    lastImportNotice[role.Id] = importNotice = role.Name + " · " + reason;
                    continue;
                }
                lastImportNotice.Remove(role.Id);
                actors[role.Id] = actor;
            }
            if (!localWriter && session.Receiver.GetBinding(role.Id) == null)
            {
                session.Receiver.TryBind(role.Id, actor, () => editor.ReadMirrorRigIdentity(actor) ?? "");
            }
            if (previewPlayer && localLayout != null)
            {
                if (previews.TryGetValue(role.Id, out var oldPreview) &&
                    (!editor.ActorWorkspaceEntries.Contains(oldPreview) || !editor.OwnsMirrorVirtualActor(oldPreview)))
                {
                    RemovePreview(role.Id);
                    nextImport.Remove(role.Id);
                }
                if ((!previews.TryGetValue(role.Id, out var previous) || !editor.ActorWorkspaceEntries.Contains(previous)) && Environment.TickCount64 >= nextImport.GetValueOrDefault(role.Id)
                    && session.Receiver.View.Actors.TryGetValue(role.Id, out var remote)
                    && remote.Profile.Data.GetProperty("layoutId").GetString() == localLayout)
                {
                    nextImport[role.Id] = Environment.TickCount64 + 750;
                    var copy = editor.SpawnMirrorVirtualActor(a => session.Receiver.TryBind(role.Id, a,
                        () => editor.ReadMirrorRigIdentity(a) ?? "", preview: true), role.Name);
                    if (copy != null)
                    {
                        editor.MarkTransientRoomActor(copy);
                        previews[role.Id] = copy;
                    }
                    else importNotice = "自身镜像生成失败 · " + editor.ActorSpawnStatus;
                }
                session.Receiver.SetPreviewDisplay(role.Id, previewDisplay);
            }
        }
        foreach (var id in listed.Where(id => !roster.Roles.Any(r => r.Id == id)).ToArray())
        {
            RemovePreview(id);
            nextImport.Remove(id); lastImportNotice.Remove(id);
            if (id == playerRole && writing.Contains(id))
            {
                listed.Remove(id);
                continue; // A changing layout or roster gap does not create a second player role.
            }
            if (writing.Remove(id)) Observe(session.YieldControl(id));
            RemoveRemoteActor(id, retain: true);
            rigs.Remove(id); listed.Remove(id);
            if (!writing.Contains(id)) localRoleIds.Remove(id);
        }
    }

    private void RemoveRemoteActor(Guid role, bool retain = false)
    {
        if (!actors.Remove(role, out var entry)) return;
        if (retain) room?.Receiver.KeepActor(role);
        room?.Receiver.Unbind(role);
        if (editor.IsTransientRoomActor(entry)) editor.RemoveMirrorVirtualActor(entry);
        else if (retain && editor.IsRetainedRoomActor(entry)) RestoreActorTracks(role, entry);
        receivedTracks.Remove(role);
        receivedTrackRevisions.Remove(role);
    }

    private readonly Dictionary<Guid, string> lastImportNotice = [];
    private void RemovePreview(Guid id)
    {
        if (!previews.Remove(id, out var copy)) return;
        room?.Receiver.Unbind(id);
        editor.RemoveMirrorVirtualActor(copy);
    }

    private static string Failure(Task operation) => operation.Exception?.GetBaseException() switch
    {
        MirrorRelayFailure { Kind: MirrorRelayFailureKind.HandshakeTimeout } => "连接房间中继超时（尚未建立 WSS）",
        MirrorRelayFailure { Kind: MirrorRelayFailureKind.ReplyTimeout } => "已连接中继，等待房间协议回复超时",
        MirrorRelayFailure { Kind: MirrorRelayFailureKind.Tls } => "房间中继 TLS 证书或握手验证失败",
        MirrorRelayFailure { Kind: MirrorRelayFailureKind.Proxy } => "当前代理拒绝了房间中继连接",
        MirrorRelayFailure { Kind: MirrorRelayFailureKind.Unreachable } => "当前网络无法到达房间中继",
        MirrorRelayFailure => "房间中继未接受 WebSocket 握手",
        System.Text.Json.JsonException => "房间中继回复的协议数据无效",
        InvalidOperationException error => error.Message,
        _ => operation.IsCanceled ? "连接已取消" : "房间中继连接失败"
    };
    private void Observe(Task operation) => _ = operation.ContinueWith(t =>
        log.Debug(t.Exception!.GetBaseException(), "AAA room operation ended"), CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    internal void ReleaseOnFramework() => Close("角色同步中断");
    internal void ShutdownOnFramework() { commands.Clear(); Close("已退出房间", retain: false); }

    private void Close(string message, bool retain = true)
    {
        nativeSharingLayouts.Clear();
        editor.NotifyRoomActorDeletion = null;
        ClearRoomFactions();
        foreach (var id in previews.Keys.ToArray()) RemovePreview(id);
        foreach (var id in actors.Keys.Where(id => !writing.Contains(id)).ToArray()) RemoveRemoteActor(id, retain);
        CloseRoomSky();
        ClearRoomWorld(apply: true);
        ClearLiveObjects();
        ClearRootEdits();
        ClearActorTracks();
        editor.LocalMirrorPlayerSource = null;
        editor.LocalMirrorPlayerPending = false;
        ClearDutyScene();
        UpdateNearbyEnemies(null);
        ApplyRoomDutyEffects?.Invoke(null, null);
        ApplyRoomDutyVfx?.Invoke(null, null);
        UpdateRoomDutyPhase(null, null);
        RequestRoomDutyFilter?.Invoke(null);
        dutySourceMissingSince = null;
        previousDutyViewingLayout = null;
        previousDutyPlaybackLayout = null;
        observationLayout = null;
        nextImport.Clear(); lastImportNotice.Clear(); playerRole = null;
        showPreview = false; showOthers = true; actorNotice = importNotice = lastPlayerIssue = null; receive = null;
        stop?.Cancel();
        if (room != null) closing = room.DisposeAsync().AsTask();
        else if (opening != null) closing = DrainAsync(opening);
        if (closing != null) Observe(closing);
        if (polling != null) Observe(polling);
        StopNetworkDiagnostics();
        ClearRoomCamera();
        ReleaseDirectorSync(null);
        room = null; opening = null; polling = null;
        roster = Empty; invitation = null; status = message; nextPoll = 0;
        actors.Clear(); listed.Clear(); writing.Clear(); rigs.Clear(); localRoleIds.Clear(); stableLocalRoles.Clear();
        pausedActors.Clear(); nextActorScan = 0;
        stop?.Dispose(); stop = null;
    }

    private static async Task DrainAsync(Task<(AaaMirrorRoomSession Room, string Code)> task)
    {
        try { await (await task.ConfigureAwait(false)).Room.DisposeAsync().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private static string? ReadDefaultRoomCode()
    {
        using var embedded = typeof(AaaMirrorRuntime).Assembly.GetManifestResourceStream("AAA.QaDefaultRoomCode");
        if (embedded == null) return null;
        using var reader = new StreamReader(embedded);
        var code = reader.ReadToEnd().Trim();
        return NetworkRoomCode.TryNormalize(code, out var normalized) ? NetworkRoomCode.Display(normalized) : null;
    }

    private static Uri? ReadRelay()
    {
        using var embedded = typeof(AaaMirrorRuntime).Assembly.GetManifestResourceStream("AAA.MirrorRelayEndpoint");
        if (embedded == null) return null;
        using var reader = new StreamReader(embedded);
        return Uri.TryCreate(reader.ReadToEnd().Trim(), UriKind.Absolute, out var address) &&
            address.Scheme == "wss" && RelayConnection.IsValidOrigin(address) ? address : null;
    }
}
