#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

// Read an explicitly chosen local actor on the controller thread.
public sealed class AaaMirrorActorSource : IDisposable
{
    private readonly TimelineController editor;
    private readonly TimelineActorEntity actor;
    private readonly Func<ulong, Guid?> resolveRole;
    private TimelineController.MirrorActorInput input;
    private readonly NativeAnimationObservations nativeActions = new();
    private Action<ActorAnimationKeyframe?>? animationDispatched;
    private Action<TimelineController.MirrorActorInput.VfxDispatch>? vfxChanged;
    private bool disposed;
    private long nextFaceReadAt;
    private IReadOnlyList<ActorFaceOverride> nativeFace = [];

    public AaaMirrorActorSource(TimelineController editor, TimelineActorEntity actor, Func<ulong, Guid?> resolveRole)
    {
        this.editor = editor;
        this.actor = actor;
        this.resolveRole = resolveRole;
        input = editor.CreateMirrorActorInput(actor);
    }

    internal event Action<ActorAnimationKeyframe?>? AnimationDispatched
    {
        add { animationDispatched += value; input.AnimationDispatched += value; }
        remove { animationDispatched -= value; input.AnimationDispatched -= value; }
    }

    internal event Action<TimelineController.MirrorActorInput.VfxDispatch>? VfxChanged
    {
        add { vfxChanged += value; input.VfxChanged += value; }
        remove { vfxChanged -= value; input.VfxChanged -= value; }
    }

    internal ActorRootKeyframe? LastNativeRoot { get; private set; }
    internal MirrorActorRoot? LastWireRoot { get; private set; }
    internal MirrorActorReadStatus ReadStatus => input.LastReadStatus;
    internal bool BindingIsCurrent => input.BindingIsCurrent;
    internal bool HasBinding => input.HasBinding;
    internal ActorModelReadback? ReadReadyModel() => input.ReadReadyModel();
    internal bool IsNativeSceneActorHidden => input.IsNativeSceneActorHidden;

    internal bool RefreshBinding()
    {
        if (disposed || input.BindingIsCurrent || !editor.HasMirrorSource(actor)) return false;
        input.Dispose();
        input = editor.CreateMirrorActorInput(actor);
        input.AnimationDispatched += animationDispatched;
        input.VfxChanged += vfxChanged;
        nativeFace = [];
        nextFaceReadAt = 0;
        return true;
    }

    internal Guid? ResolveSharedRole(ulong nativeId)
    {
        var role = resolveRole(nativeId);
        return role == Guid.Empty ? null : role;
    }

    internal void ReadActiveVfx() => input.ReadActiveVfx();
    internal bool IsVfxTargetCurrent(ActorBinding target, ulong id) => input.IsVfxTargetCurrent(target, id);
    internal void ResetNativeVfxCapture() => input.ReleaseNativeVfx();
    internal bool DetectsNativeAnimation => input.UsesNativeAnimationDetection;
    internal IReadOnlyList<NativeAnimationObservations.Detection> TakeNativeAnimationDetections() =>
        nativeActions.TakeDetections();
    internal void ResetNativeActions() => nativeActions.Clear();
    internal void ForgetNativeAction(uint slot) => nativeActions.ForgetSlot(slot);
    internal TimelineController.MirrorActorInput.AnimationSample? ReadNativeAnimation(long now,
        IReadOnlyDictionary<(uint Slot, bool Blend), string> authoredLanes)
    {
        if (input.ReadAnimation() is not { } sample) return null;
        if (DetectsNativeAnimation)
            return sample with { Phases = nativeActions.Detect(sample.Clips, sample.Phases, now, input.IsDetectedOneShot, authoredLanes) };
        var clips = sample.Clips;
        var phases = sample.Phases;
        if (authoredLanes.Count != 0)
        {
            clips = clips.Where(clip => !authoredLanes.ContainsKey((clip.Slot, clip.Blend))).ToArray();
            phases = phases.Where(phase => !authoredLanes.ContainsKey((phase.Slot, phase.Blend))).ToArray();
        }
        var observed = nativeActions.Observe(clips, phases, now, input.IsNativeOneShot);
        if (ReferenceEquals(observed, phases)) return sample;
        if (ReferenceEquals(phases, sample.Phases)) return sample with { Phases = observed };
        var bySlot = observed.ToDictionary(phase => (phase.Slot, phase.Blend));
        return sample with
        {
            Phases = sample.Phases.Select(phase => bySlot.GetValueOrDefault((phase.Slot, phase.Blend), phase)).ToArray()
        };
    }

    internal IReadOnlyList<NativeAnimationObservations.Pulse> CaptureCompletedNativeActions(
        IReadOnlyList<ActorAnimationPhase> phases, out bool preserveTransition) =>
        nativeActions.CopyToSnapshot(phases, out preserveTransition);

    public bool TryCaptureProfile(Guid role, string layoutId, string rigId, IReadOnlyList<ActorBoneId> bones,
        [NotNullWhen(true)] out MirrorActorProfile? profile)
    {
        profile = null;
        if (!input.TryReadAppearance(out var appearance)) return false;
        var name = (editor.OwnsMirrorVirtualActor(actor) ? actor.DisplayName : actor.Binding.Name).Trim();
        if (name.Length is < 1 or > 128 || name.Any(char.IsControl)) name = actor.DisplayName.Trim();
        var kind = editor.ClassifyRoomSource(actor);
        bool localPlayer = ReferenceEquals(actor, editor.LocalMirrorPlayerSource);
        if (localPlayer && editor.RoomPlayerDisplayAlias is { } alias) name = alias;
        bool environment = editor.IsDutyRoomSource(actor);
        uint entityId = actor.Binding.EntityId is < 0xE0000000 ? actor.Binding.EntityId : 0;
        MirrorDutyActor? dutyIdentity = null;
        var world = kind == MirrorNativeActorKind.Player && editor.MirrorDutyContent.HasValue
            ? editor.ReadDutyPlayerWorld(actor.Binding) : null;
        if (environment && kind == MirrorNativeActorKind.Player && (world == null || entityId == 0)) return false;
        if (editor.MirrorDutyContent is { } content &&
            (environment && kind is MirrorNativeActorKind.Npc or MirrorNativeActorKind.Hostile or MirrorNativeActorKind.Player ||
                localPlayer && kind == MirrorNativeActorKind.Player && entityId != 0))
            dutyIdentity = new(content, entityId, actor.Binding.DataId, environment) { HomeWorldId = world };
        profile = AaaMirrorPayloads.Profile(role, layoutId, rigId, bones, appearance) with
        {
            DisplayName = name.Length is >= 1 and <= 128 && !name.Any(char.IsControl) ? name : null,
            LocalPlayer = localPlayer,
            HostilePeers = localPlayer ? editor.RoomPlayerHostilePeers : null,
            DutyActor = dutyIdentity,
            NativeKind = kind,
            NativeNpc = kind is MirrorNativeActorKind.Npc or MirrorNativeActorKind.Hostile ? editor.ReadNativeNpc(actor.Binding) : null
        };
        return true;
    }

    public bool TryCaptureFrame(MirrorActorProfile profile, bool poseMode, [NotNullWhen(true)] out MirrorActorFrame? frame)
        => TryCaptureFrame(profile, poseMode, null, out frame);

    internal bool TryCaptureFrame(MirrorActorProfile profile, bool poseMode, Func<IReadOnlyList<AaaActiveVfx>?>? readActiveVfx,
        [NotNullWhen(true)] out MirrorActorFrame? frame, bool allowMissingAnimation = false,
        AaaDirectorActor? directorActor = null, TimelineController.MirrorActorInput.AnimationSample? animation = null,
        bool animationSampled = false, AaaDutyEffects? dutyEffects = null)
    {
        frame = null;
        if (!input.TryRead(out var sample, allowMissingAnimation, animation, animationSampled)) return false;
        var effects = new AaaLiveEffects(sample.Visible, sample.Parameters, sample.Weapons, sample.Eyes, CaptureGaze(sample.Gaze))
        {
            ActiveVfx = readActiveVfx?.Invoke(),
            MountId = sample.MountId,
            Mount = sample.Mount,
            DirectorActor = directorActor,
            DutyEffects = dutyEffects,
            NativeAnimationDetection = animationSampled && DetectsNativeAnimation && !poseMode,
            TimelineStance = poseMode || directorActor != null ? null : sample.Stance,
        };

        var face = editor.ReadAuthoredFaceControls(actor);
        if (face.Count == 0 && editor.CapturesKtisisFace(actor))
        {
            long now = Environment.TickCount64;
            if (now >= nextFaceReadAt)
            {
                nativeFace = editor.ReadKtisisFace(actor);
                nextFaceReadAt = now + 100;
            }
            face = nativeFace;
        }
        else
        {
            nativeFace = [];
            nextFaceReadAt = 0;
        }
        var phases = sample.AnimationPhases;
        if (poseMode && phases.Any(phase => phase.NativeStartedAtMs.HasValue))
            phases = phases.Select(phase => phase with { NativeStartedAtMs = null }).ToArray();
        frame = AaaMirrorPayloads.FrameFromEditor(profile, sample.Root, sample.Animations, effects, editor, actor, poseMode, phases, face);
        LastNativeRoot = sample.Root;
        LastWireRoot = frame.Root;
        return true;
    }

    private IReadOnlyList<AaaGaze> CaptureGaze(ActorGazePose? pose)
    {
        if (pose == null) return [];
        var channels = new List<AaaGaze>(3);
        Add(ActorGazeChannel.Torso, pose.TorsoEnabled, pose.TorsoTarget, pose.TorsoNativeMode, pose.TorsoFollowCamera);
        Add(ActorGazeChannel.Head, pose.HeadEnabled, pose.HeadTarget, pose.HeadNativeMode, pose.HeadFollowCamera);
        Add(ActorGazeChannel.Eyes, pose.EyesEnabled, pose.EyesTarget, pose.EyesNativeMode, pose.EyesFollowCamera);
        return channels;

        void Add(ActorGazeChannel channel, bool enabled, Vector3 position, uint? mode, bool followsCamera)
        {
            uint bit = 1u << (int)channel;
            if ((pose.Channels & bit) == 0 || mode > 3) return;
            if (mode == 1 && (pose.ResolvedObjectChannels & bit) == 0) enabled = false;
            if (!AaaMirrorPayloads.Finite(position, 100_000))
            {
                position = Vector3.Zero;
                enabled = false;
            }
            uint nativeMode = !enabled ? 0u : mode == 2 && !followsCamera ? 2u : 3u;
            channels.Add(new(channel, enabled, position, nativeMode, null, FollowCamera: false));
        }
    }

    public void Dispose()
    {
        disposed = true;
        input.Dispose();
    }
}
