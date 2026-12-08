#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dalamud.Plugin.Services;
using System.Text.Json;
using TimelineRecorder.Entities;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace AaaP2p;

internal enum MirrorOwnPlaybackProgress { Hidden, NoState, WaitingForLayout, InvalidPayload, Attach, Model, Frame, Current }

// The framework thread owns these targets. A network reader only updates PhantomView.
internal sealed class AaaRoomPlayback(TimelineController editor, Func<TimelineActorEntity, string> readRig,
    Func<ushort, bool>? hasAnimation, TimeProvider? clock = null) : IDisposable
{
    private sealed class Binding(TimelineActorEntity actor, AaaMirrorActorTarget target, Guid role)
    {
        internal TimelineActorEntity Actor { get; } = actor;
        internal AaaMirrorActorTarget Target { get; } = target;
        internal MirrorActorPlayback Playback { get; } = new(target, role);
        internal string? Layout { get; set; }
        internal long ProfileRevision { get; set; }
        internal long Version { get; set; }
        internal bool Native { get; init; }
    }

    private readonly Dictionary<Origin, Binding> bindings = new();
    private readonly Dictionary<Origin, long> nextNativeAttach = new();
    private readonly bool usesNativeCarriers = editor.LocalRoomEntities?.RemotePresentationEnabled == true;
    private static readonly IReadOnlyDictionary<string, JsonElement> NoProject = new Dictionary<string, JsonElement>();
    private string? layout;
    private long nextOwnAttach;
    internal MirrorOwnPlaybackProgress OwnProgress { get; private set; }

    internal MirrorActorPlaybackStatus Advance(PhantomView view, string? loadedLayout, DateTimeOffset now,
        MirrorRootDisplay? ownDisplay = null)
    {
        OwnProgress = view.ShowOwnPhantom ? MirrorOwnPlaybackProgress.NoState : MirrorOwnPlaybackProgress.Hidden;
        string? previousLayout = layout;
        layout = loadedLayout;
        var visible = view.TakePlayback().Where(item => item.State.Packets != null).ToDictionary(item => item.State.Source);
        foreach (var old in nextNativeAttach.Keys.Where(origin => !visible.ContainsKey(origin)).ToArray())
            nextNativeAttach.Remove(old);
        foreach (var (origin, attached) in bindings.ToArray())
            if (!visible.ContainsKey(origin) || !attached.Target.BindingIsCurrent ||
                attached.Native && editor.LocalRoomEntities?.TracksRemotePresentation(attached.Actor.Binding) != true)
                Detach(origin);

        if (!visible.Values.Any(item => item.Own)) nextOwnAttach = 0;
        var status = MirrorActorPlaybackStatus.WaitingForProfile;
        foreach (var (origin, (remote, cues, own)) in visible)
        {
            var packets = remote.Packets!;
            bindings.TryGetValue(origin, out var binding);
            bool stateChanged = binding == null || remote.Version > binding.Version;
            if (stateChanged)
            {
                MirrorActorProfile profile;
                ActorRootKeyframe initialRoot;
                try
                {
                    profile = remote.Profile("");
                    if ((binding == null || binding.Native) && !string.Equals(profile.LayoutId, loadedLayout, StringComparison.Ordinal))
                    {
                        if (binding != null) Detach(origin);
                        Observe(MirrorActorPlaybackStatus.WaitingForLayout, own);
                        continue;
                    }
                    _ = AaaMirrorPayloads.ReadAppearance(profile);
                    initialRoot = AaaMirrorPayloads.ReadFrame(profile, remote.Frame(), profile.RigId, _ => null).Root;
                }
                catch (Exception error) when (error is JsonException or InvalidDataException)
                {
                    Detach(origin);
                    if (own) OwnProgress = MirrorOwnPlaybackProgress.InvalidPayload;
                    continue;
                }

                if (binding == null)
                {
                    if (!own || Environment.TickCount64 >= nextOwnAttach)
                    {
                        binding = Attach(origin, profile, own, initialRoot);
                        if (own && binding == null) nextOwnAttach = Environment.TickCount64 + 1000;
                    }
                    if (binding == null)
                    {
                        Observe(MirrorActorPlaybackStatus.WaitingForTarget, own);
                        continue;
                    }
                }
                if (binding.ProfileRevision != remote.ProfileRevision)
                {
                    binding.ProfileRevision = remote.ProfileRevision;
                    binding.Layout = profile.LayoutId;
                    if (profile.DisplayName is { } name)
                        editor.UpdateRoomCarrierName(binding.Actor, name);
                }
            }
            if (binding == null) continue;
            bool matchingLayout = string.Equals(binding.Layout, loadedLayout, StringComparison.Ordinal);
            if (!matchingLayout && binding.Native)
            {
                Detach(origin);
                Observe(MirrorActorPlaybackStatus.WaitingForLayout, own);
                continue;
            }
            if (!matchingLayout && string.Equals(binding.Layout, previousLayout, StringComparison.Ordinal))
                binding.Playback.ReplaceOutput(enabled: true);
            if (stateChanged || matchingLayout && cues.Length != 0)
            {
                var actorProfile = new MirrorProfile(binding.ProfileRevision, packets.Profile) { OwnerId = origin.Member };
                var frame = new MirrorState(remote.Version, binding.ProfileRevision, packets.Frame);
                var replica = new MirrorReplicaView(remote.Version, null, NoProject, null)
                {
                    Actors = new Dictionary<Guid, MirrorActorStream> { [origin.Actor] = new(actorProfile, frame) }
                };
                binding.Playback.Accept(new(replica, matchingLayout ? cues : []), now);
                binding.Version = remote.Version;
            }
            if (own) binding.Target.SetOwnRootDisplay(ownDisplay ?? MirrorRootDisplay.Default);
            Observe(binding.Playback.Advance(now, loadedLayout), own);
        }
        return status;

        void Observe(MirrorActorPlaybackStatus candidate, bool own)
        {
            if (own)
                OwnProgress = candidate switch
                {
                    MirrorActorPlaybackStatus.Current => MirrorOwnPlaybackProgress.Current,
                    MirrorActorPlaybackStatus.WaitingForLayout => MirrorOwnPlaybackProgress.WaitingForLayout,
                    MirrorActorPlaybackStatus.WaitingForTarget => MirrorOwnPlaybackProgress.Attach,
                    MirrorActorPlaybackStatus.WaitingForModel => MirrorOwnPlaybackProgress.Model,
                    _ => MirrorOwnPlaybackProgress.Frame
                };
            if (candidate == MirrorActorPlaybackStatus.Current || status == MirrorActorPlaybackStatus.WaitingForProfile)
                status = candidate;
        }
    }

    internal Guid? ResolveNativeRole(ulong nativeId)
    {
        var matches = bindings.Where(item => item.Value.Target.CanReceiveLinkedEffects(layout, item.Value.ProfileRevision) &&
            editor.MatchesMirrorActorTarget(item.Value.Actor.Binding, nativeId))
            .Select(item => item.Key.Actor).Distinct().Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal void PauseNetwork()
    {
        foreach (var binding in bindings.Values) binding.Playback.ReplaceOutput(enabled: true);
    }

    internal void LogOwnRoot(PhantomView view, Guid role, ActorRootKeyframe? source, MirrorActorRoot? wire,
        IPluginLog log)
    {
        foreach (var item in view.TakePlayback())
        {
            if (!item.Own || item.State.Source.Actor != role || item.State.Packets == null ||
                !bindings.TryGetValue(item.State.Source, out var binding)) continue;
            var host = item.State.Frame().Root;
            var decoded = binding.Target.DecodedRoot;
            var written = binding.Target.WrittenRoot;
            var native = binding.Target.ReadNativeRoot();
            var delta = native?.Position - host.Position;
            log.Information("AAA own mirror root Layout={Layout} Version={Version} Source={Source} Wire={Wire} " +
                "Host={Host} Decoded={Decoded} Applied={Applied} Native={Native} HostError={HostError} Distance={Distance} " +
                "Writer={Writer} RootSequence={RootSequence} RootTimestamp={RootTimestamp} Writes={Writes}",
                layout, item.State.Version, Describe(source), DescribeWire(wire), DescribeWire(host), Describe(decoded),
                Describe(written), Describe(native), delta, delta?.Length(), binding.Target.RootWrite.Writer,
                binding.Target.RootWrite.Sequence, binding.Target.RootWrite.Timestamp, binding.Target.RootWrite.Count);
            return;
        }

        static string Describe(ActorRootKeyframe? root) =>
            root == null ? "unavailable" : DescribeWire(new(root.Position, root.Rotation, root.ModelRotation));
        static string DescribeWire(MirrorActorRoot? root) => root is not { } value ? "unavailable" :
            FormattableString.Invariant($"{value.Position} yaw={value.Yaw:R} rotation={value.Rotation}");
    }

    private Binding? Attach(Origin origin, MirrorActorProfile profile, bool own, ActorRootKeyframe initialRoot)
    {
        Binding? binding = null;
        bool useNative = usesNativeCarriers && !own;
        if (useNative && (editor.LocalRoomEntities?.CanUseNativeRoomBackend != true ||
            Environment.TickCount64 < nextNativeAttach.GetValueOrDefault(origin))) return null;
        var spawned = useNative
            ? editor.SpawnLocalRoomEntity(profile.NativeKind == MirrorNativeActorKind.None ? MirrorNativeActorKind.Player : profile.NativeKind,
                profile.NativeNpc, profile.DisplayName ?? "AAA 模拟单位", initialRoot, Bind, remotePresentation: true)
            : editor.SpawnMirrorVirtualActor(Bind);
        if (spawned != null && binding != null) bindings.Add(origin, binding);
        else if (useNative) nextNativeAttach[origin] = Environment.TickCount64 + 1000;
        return binding;

        bool Bind(TimelineActorEntity actor)
        {
            var target = new AaaMirrorActorTarget(editor, actor, () => readRig(actor), role => Resolve(origin, role), hasAnimation, clock);
            if (!target.TryReserve()) return false;
            if (useNative) actor.MirrorAssignment = new(origin.Room, origin.Member, origin.Actor);
            binding = new(actor, target, origin.Actor) { Native = useNative };
            return true;
        }
    }

    private ActorBinding? Resolve(Origin source, Guid role)
    {
        if (bindings.TryGetValue(source with { Actor = role }, out var owner)) return Ready(owner);
        var matches = bindings.Where(item => item.Key.Room == source.Room && item.Key.Actor == role).Take(2).ToArray();
        return matches.Length == 1 ? Ready(matches[0].Value) : null;

        ActorBinding? Ready(Binding binding) => binding.Target.CanReceiveLinkedEffects(layout, binding.ProfileRevision)
            ? binding.Actor.Binding : null;
    }

    private void Detach(Origin source)
    {
        if (!bindings.Remove(source, out var binding)) return;
        bool owns = binding.Target.BindingIsCurrent;
        try { binding.Playback.Reset(); }
        finally
        {
            binding.Target.ReleaseReservation();
            if (owns) editor.RemoveMirrorVirtualActor(binding.Actor);
        }
    }

    public void Dispose()
    {
        foreach (var key in bindings.Keys.ToArray()) Detach(key);
    }
}
