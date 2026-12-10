#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    private MirrorDutyScene? dutyScene;
    private MirrorDutyLayout? previousDutyViewingLayout;
    private string? previousDutyPlaybackLayout;

    internal Action<RoomDutyFilterRequest?>? RequestRoomDutyFilter { private get; set; }
    private long? dutySourceMissingSince;

    internal Guid? ActiveRoomId => room?.Receiver.RoomId;

    internal RoomAreaOffer? ReadRoomAreaOffer()
    {
        if (room is not { Host: null } || roster.Members.Any(member => member.Id == Guid.Empty && !member.Online))
            return null;
        RoomAreaOffer? offer = null;
        foreach (var (role, actor) in room.Receiver.View.Actors)
        {
            if (actor.Profile.OwnerId != Guid.Empty || actor.Profile.Data.ValueKind != JsonValueKind.Object ||
                !actor.Profile.Data.TryGetProperty("localPlayer", out var player) || player.ValueKind != JsonValueKind.True ||
                ReadRoomActorArea(role) is not { } area) continue;
            if (offer.HasValue) return null;
            offer = area;
        }
        return offer;
    }

    internal RoomAreaOffer? ReadRoomActorArea(Guid role)
    {
        if (room is not { } active || active.Receiver.Completion.IsCompleted ||
            active.Receiver.RoomId is not { } id || localRoleIds.Contains(role) || writing.Contains(role) ||
            !active.Receiver.View.Actors.TryGetValue(role, out var actor)) return null;

        var profile = actor.Profile;
        if (profile.OwnerId is not { } owner ||
            !roster.Members.Any(member => member.Id == owner && member.Online) ||
            profile.Data.ValueKind != JsonValueKind.Object ||
            profile.Data.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True ||
            !profile.Data.TryGetProperty("layoutId", out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } layout || !MirrorDutyLayout.ReadFields(layout, out ulong key, out _, out _, out _) ||
            (uint)key is 0 or > ushort.MaxValue) return null;

        Vector3? position = actor.State is { ReceivedAtMs: double received } frame &&
            frame.ProfileRevision == profile.Revision && MirrorMotionBuffer.MonotonicMilliseconds() - received <= 6_000
            ? ReadRoomAreaPosition(frame.Data, role) : null;
        return new(id, role, (uint)key, (uint)(key >> 32), position) { Layout = layout };
    }

    private static Vector3? ReadRoomAreaPosition(JsonElement data, Guid role)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("roleId", out var actor) ||
            actor.ValueKind != JsonValueKind.String || !actor.TryGetGuid(out var readRole) || readRole != role ||
            !data.TryGetProperty("root", out var root) || root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("position", out var position) || position.ValueKind != JsonValueKind.Object ||
            !ReadCoordinate(position, "x", out float x) || !ReadCoordinate(position, "y", out float y) ||
            !ReadCoordinate(position, "z", out float z)) return null;
        return new(x, y, z);
    }

    private static bool ReadCoordinate(JsonElement position, string name, out float coordinate)
    {
        coordinate = default;
        return position.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetSingle(out coordinate) && float.IsFinite(coordinate);
    }

    internal RoomDutyOffer? ReadRoomDutyOffer()
    {
        if (room is not { Host: null } guest || guest.Receiver.Completion.IsCompleted ||
            guest.Receiver.RoomId is not { } id ||
            roster.Members.Any(member => member.Id == Guid.Empty && !member.Online) ||
            AaaMirrorRoomSession.FindHostDutyLayout(guest.Receiver.View) is not { } host ||
            guest.Receiver.View.Actors[host.Role].State is not { ReceivedAtMs: double received } frame ||
            frame.ProfileRevision != host.ProfileRevision ||
            MirrorMotionBuffer.MonotonicMilliseconds() - received > 6_000) return null;

        return RoomDutyOffer.Read(id, host.Role, host.Layout, host.Content);
    }

    private bool hideDutySpectators;
    internal bool AllowLegacyDutyProjection { private get; set; }

    internal void SetHostSpectatorsHidden(bool hidden) => commands.Enqueue(() => hideDutySpectators = hidden);

    private string? ResolveDutyProjection(string? receiveLayout, RoomDutyOffer? sourceDuty)
    {
        string? projection = null;
        if (sourceDuty is { } source && receiveLayout != null &&
            room?.ReadHostDutyEffects() is { } effects && effects.Layout == receiveLayout &&
            effects.Effects.Content == source.Content)
            projection = DutyProjectionLayout.Create(source.HostRole, receiveLayout, effects.Effects.Visit,
                effects.Effects.LayerSelection?.Key ?? 0);

        return projection;
    }

    private string? ReadDutyReceiveLayout(string? local, MirrorDutyLayout? viewing)
    {
        if (local == null || viewing is not { } scope) return local;
        if (AaaMirrorRoomSession.FindHostDutyLayout(room!.Receiver.View) is not { } host ||
            host.Content != scope.Content || !scope.MatchesResource(local, host.Layout))
        {
            // Temporarily missing profile metadata can occur during a host layout transition.
            long now = Environment.TickCount64;
            dutySourceMissingSince ??= now;
            RequestRoomDutyFilter?.Invoke(now - dutySourceMissingSince >= 1500
                ? null : new(scope, Guid.Empty, 0));
            return null;
        }
        dutySourceMissingSince = null;
        var source = room.ReadHostDutyEffects();
        var layers = source?.Layout == host.Layout ? source.Effects.LayerSelection : null;
        if (scope.Layers.HasVariants || layers != null)
            RequestRoomDutyFilter?.Invoke(new(scope, source?.Effects.Visit ?? Guid.Empty, layers?.Key ?? 0));
        if (!scope.Layers.HasVariants && layers == null) return scope.Matches(local, host.Layout) ? host.Layout : null;
        // The native raw selector is commonly zero on both clients. The effect snapshot
        // shares the actor clock, so reject mixed or pending layers at the same point.
        return scope.Layers.Selection is uint key && layers?.Key == key ? host.Layout : null;
    }

    private void UpdateDutyViewingBindings(MirrorDutyLayout? viewing, string? playbackLayout)
    {
        if ((viewing != null || previousDutyViewingLayout != null) &&
            (viewing != previousDutyViewingLayout || playbackLayout != previousDutyPlaybackLayout))
        {
            // An isolated view must not retain transient performers from the previous layout.
            foreach (var role in actors.Keys.Where(role => !writing.Contains(role) &&
                room!.Receiver.View.Actors.TryGetValue(role, out var stream) &&
                (AaaMirrorActorReceiver.IsDutyProjection(stream.Profile) ||
                    AaaMirrorActorReceiver.ReadDutyIdentity(stream.Profile.Data) is { Environment: true })).ToArray())
            {
                RemoveRemoteActor(role);
                nextImport.Remove(role);
                lastImportNotice.Remove(role);
            }
        }
        previousDutyViewingLayout = viewing;
        previousDutyPlaybackLayout = viewing != null ? playbackLayout : null;
    }
    private Guid dutyVisit;
    private long nextDutySample;
    private AaaDutyEffects? publishedDutyEffects;
    internal Action<string?, AaaHostDutyEffects?>? ApplyRoomDutyEffects { private get; set; }
    internal Action<string?, AaaHostDutyEffects?>? ApplyRoomDutyVfx { private get; set; }
    internal Action<string?, AaaHostDutyEffects?, bool>? ApplyRoomDutyPhase { private get; set; }
    private bool hadRoomDutyPhase;

    private void UpdateRoomDutyPhase(string? layout, AaaHostDutyEffects? state)
    {
        bool known = state?.Effects.Phase != null;
        if (ApplyRoomDutyPhase is { } apply && (known || hadRoomDutyPhase))
            apply(layout, state, !editor.HasWeatherOverrideForDuty);
        hadRoomDutyPhase = known;
    }
    internal Func<MirrorDutyScene, Guid, AaaDutyEffects?> CaptureDutyEffects { private get; set; } = NativeDutyEffects.Capture;
    internal Action<MirrorDutyScene, Guid>? ObserveDutyScheduler { private get; set; }
    internal Action? ResetDutyScheduler { private get; set; }

    internal Func<Guid, NativeSceneModel[]?>? ReadPublishedSceneModels { private get; set; }
    internal Func<Guid, NativeSceneVfxFrame?>? ReadPublishedSceneVfx { private get; set; }
    private (string Layout, Guid Visit)? sceneVfxScope;

    private AaaDutyEffects? ReadPublishedDutyEffects(string? layout, long now)
    {
        if (layout == null)
        {
            sceneVfxScope = null;

            publishedDutyEffects = null;
            nextDutySample = 0;
            return null;
        }
        if (dutyScene is { } current)
        {
            sceneVfxScope = null;

            ObserveDutyScheduler?.Invoke(current, dutyVisit);
            if (now >= nextDutySample)
            {
                nextDutySample = now + 50;
                var effects = CaptureDutyEffects(current, dutyVisit);
                var models = ReadPublishedSceneModels?.Invoke(dutyVisit);
                publishedDutyEffects = models == null ? effects :
                    (effects ?? new(dutyVisit, current.Content, 0, [], [])) with { SceneModels = models };
            }
            return publishedDutyEffects;
        }

        if (sceneVfxScope is not { } scope || scope.Layout != layout)
        {
            scope = (layout, Guid.NewGuid());
            sceneVfxScope = scope;
            nextDutySample = 0;
        }
        var frame = ReadPublishedSceneVfx?.Invoke(scope.Visit);
        if (frame == null)
        {

            publishedDutyEffects = null;
            return null;
        }
        if (publishedDutyEffects == null || now >= nextDutySample)
        {
            nextDutySample = now + 50;
            publishedDutyEffects = new(scope.Visit, 0, 0, [], [])
            {
                WorldVfx = frame.Placed, SchedulerVfx = frame.Scheduled,
                SchedulerPulses = frame.Pulses, PulsesMeasuredAt = now,
                SceneModels = ReadPublishedSceneModels?.Invoke(scope.Visit),
            };
        }

        return publishedDutyEffects;
    }
    private readonly Dictionary<Guid, TimelineActorEntity> dutyPublications = [];

    private void UpdateDutyScene(string? layout, MirrorDutyScene? current, MirrorLayoutReadiness readiness)
    {
        // A missing sample during loading does not mean that the duty was removed.
        if (layout == null)
        {
            ResetDutyScheduler?.Invoke();
            nextDutySample = 0;
            return;
        }
        if (dutyScene == current) return;
        ClearDutyScene();
        dutyScene = current;
        if (current.HasValue) dutyVisit = Guid.NewGuid();
        editor.MirrorDutyContent = current?.Content;
        nextActorScan = 0;
    }

    private void ClearDutyScene()
    {
        foreach (var role in dutyPublications.Keys.ToArray()) RetireDutyPublication(role);
        dutyScene = null;
        dutyVisit = Guid.Empty;
        sceneVfxScope = null;

        nextDutySample = 0;
        publishedDutyEffects = null;
        ResetDutyScheduler?.Invoke();
        editor.MirrorDutyContent = null;
    }

    private void DiscoverDutyActors(MirrorDutyScene scene, string layout)
    {
        var workspace = editor.ActorWorkspaceEntries.Where(actor => editor.IsObservableRoomModel(actor.Binding)).ToArray();
        var direct = room!.Receiver.ReadDirectDutyPlayers(layout);
        var player = editor.LocalMirrorPlayerSource?.Binding;
        var inScene = editor.ReadDutyRoomActors().Where(binding => editor.IsObservableRoomModel(binding) &&
                (!TimelineController.IsNativePlayerBinding(binding) ||
                    binding.EntityId is > 0 and < 0xE0000000 &&
                    editor.ReadDutyPlayerWorld(binding) is { } world &&
                    (player == null || !TimelineController.SameRoomModel(player, binding)) &&
                    !direct.ContainsKey(new(scene.Content, binding.EntityId, world))) &&
                !workspace.Any(actor => TimelineController.SameRoomModel(actor.Binding, binding))).ToArray();
        foreach (var (role, actor) in dutyPublications.ToArray())
            if (!inScene.Any(binding => TimelineController.SameRoomModel(actor.Binding, binding)))
                RetireDutyPublication(role);

        int capacity = roster.ExtendedDutyActors ? TransportSocket.MaxActorRecords : TransportSocket.StandardActorRecords;
        // Leave one slot free for the next member. Pending publications already occupy slots.
        int available = capacity - 1 - roster.Roles.Select(role => role.Id).Concat(writing).Distinct().Count();
        if (roster.ExtendedDutyActors)
            available = Math.Min(available, TransportSocket.ExtendedDutyActorRecords - dutyPublications.Count);
        if (available <= 0) return;
        foreach (var binding in inScene)
        {
            if (dutyPublications.Values.Any(actor => TimelineController.SameRoomModel(actor.Binding, binding)) ||
                !editor.CanReadDutyRoomModel(binding)) continue;
            var actor = new TimelineActorEntity(string.IsNullOrWhiteSpace(binding.Name)
                ? $"副本单位 {binding.ObjectIndex}" : binding.Name) { Binding = binding };
            var role = Guid.NewGuid();
            editor.RegisterDutyRoomSource(actor);
            if (!StartWriting(role, actor))
            {
                editor.UnregisterDutyRoomSource(actor);
                continue;
            }
            actors.Add(role, actor);
            dutyPublications.Add(role, actor);
            if (--available == 0) break;
        }
    }

    private void RetireDutyPublication(Guid role)
    {
        if (dutyPublications.Remove(role, out var source)) editor.UnregisterDutyRoomSource(source);
        writing.Remove(role);
        actors.Remove(role);
        rigs.Remove(role);
        ForgetPublishedActorTracks(role);
        Observe(room!.DeletePublishedActor(role));
    }
}
