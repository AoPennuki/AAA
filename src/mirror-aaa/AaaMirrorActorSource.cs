#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using TimelineRecorder.Entities;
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
    private Action<ActorAnimationKeyframe?>? animationDispatched;
    private Action<TimelineController.MirrorActorInput.VfxDispatch>? vfxChanged;
    private bool disposed;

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

    internal bool RefreshBinding()
    {
        if (disposed || input.BindingIsCurrent || !editor.ActorWorkspaceEntries.Contains(actor)) return false;
        input.Dispose();
        input = editor.CreateMirrorActorInput(actor);
        input.AnimationDispatched += animationDispatched;
        input.VfxChanged += vfxChanged;
        return true;
    }

    internal Guid? ResolveSharedRole(ulong nativeId)
    {
        var role = resolveRole(nativeId);
        return role == Guid.Empty ? null : role;
    }

    internal void ReadActiveVfx() => input.ReadActiveVfx();

    public bool TryCaptureProfile(Guid role, string layoutId, string rigId, IReadOnlyList<ActorBoneId> bones,
        [NotNullWhen(true)] out MirrorActorProfile? profile)
    {
        profile = null;
        if (!input.TryReadAppearance(out var appearance)) return false;
        var name = actor.Binding.Name.Trim();
        if (name.Length is < 1 or > 128 || name.Any(char.IsControl)) name = actor.DisplayName.Trim();
        profile = AaaMirrorPayloads.Profile(role, layoutId, rigId, bones, appearance) with
        {
            DisplayName = name.Length is >= 1 and <= 128 && !name.Any(char.IsControl) ? name : null
        };
        return true;
    }

    public bool TryCaptureFrame(MirrorActorProfile profile, bool poseMode, [NotNullWhen(true)] out MirrorActorFrame? frame)
        => TryCaptureFrame(profile, poseMode, null, out frame);

    internal bool TryCaptureFrame(MirrorActorProfile profile, bool poseMode, Func<IReadOnlyList<AaaActiveVfx>?>? readActiveVfx,
        [NotNullWhen(true)] out MirrorActorFrame? frame, bool allowMissingAnimation = false)
    {
        frame = null;
        if (!input.TryRead(out var sample, allowMissingAnimation)) return false;
        var effects = new AaaLiveEffects(sample.Visible, sample.Parameters, sample.Weapons, sample.Eyes, CaptureGaze(sample.Gaze))
        {
            ActiveVfx = readActiveVfx?.Invoke(),
        };
        frame = AaaMirrorPayloads.FrameFromEditor(profile, sample.Root, sample.Animations, effects, editor, actor, poseMode,
            sample.AnimationPhases);
        LastNativeRoot = sample.Root;
        LastWireRoot = frame.Root;
        return true;
    }

    private IReadOnlyList<AaaGaze> CaptureGaze(ActorGazePose? pose)
    {
        if (pose == null) return [];
        var channels = new List<AaaGaze>(3);
        Add(ActorGazeChannel.Torso, pose.TorsoEnabled, pose.TorsoTarget, pose.TorsoNativeMode, pose.TorsoNativeTargetId,
            pose.TorsoFollowCamera);
        Add(ActorGazeChannel.Head, pose.HeadEnabled, pose.HeadTarget, pose.HeadNativeMode, pose.HeadNativeTargetId,
            pose.HeadFollowCamera);
        Add(ActorGazeChannel.Eyes, pose.EyesEnabled, pose.EyesTarget, pose.EyesNativeMode, pose.EyesNativeTargetId,
            pose.EyesFollowCamera);
        return channels;

        void Add(ActorGazeChannel channel, bool enabled, Vector3 position, uint? mode, ulong target, bool followsCamera)
        {
            if ((pose.Channels & (1u << (int)channel)) == 0 || !AaaMirrorPayloads.Finite(position, 100_000) || mode > 3)
                return;
            if (followsCamera) mode = 3;
            Guid? role = mode == 1 && target != 0 ? ResolveSharedRole(target) : null;
            channels.Add(new(channel, enabled && (mode != 1 || role.HasValue), position, mode, role, FollowCamera: false));
        }
    }

    public void Dispose()
    {
        disposed = true;
        input.Dispose();
    }
}
