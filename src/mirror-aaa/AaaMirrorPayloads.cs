#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Recording;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

public sealed record AaaLiveEffects(bool Visible, IReadOnlyList<ActorParameterKeyframe> Parameters,
    ActorWeaponVisibility? Weapons, NativeEyeKeyframe? Eyes, IReadOnlyList<AaaGaze> Gaze)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ushort? MountId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ActorMountFrame? Mount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ActorFaceOverride>? FaceControls { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Quaternion? HeadRotation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ActorRenderedGaze>? RenderedGaze { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AaaActiveVfx>? ActiveVfx { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AaaDirectorActor? DirectorActor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AaaDutyEffects? DutyEffects { get; init; }
}
public sealed record AaaDirectorActor(string ProjectSha256, long TransportRevision, int Slot);
public sealed record AaaActiveVfx(string Instance, uint DisplayId, string Asset, Guid? TargetRole)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? NativeSelfStartedAtMs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? NativeStartedAtMs { get; init; }

    internal ActorVfxEventKeyframe ToKeyframe() => new()
    {
        Id = Instance, DisplayId = DisplayId, ResourcePath = Asset,
        TargetMode = TargetRole.HasValue ? ActorVfxTargetMode.CurrentTarget : ActorVfxTargetMode.Self,
    };
}
public sealed record AaaGaze(ActorGazeChannel Channel, bool Enabled, Vector3 Position, uint? NativeMode,
    Guid? TargetRole, bool FollowCamera)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Vector3? FallbackPosition { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LocalRoomTarget { get; init; }
}
// Values come from authored controls. IK positions use actor model space.
public sealed record AaaPoseEdits(IReadOnlyDictionary<ActorBoneId, ActorBoneAdjustment> Bones,
    IReadOnlyDictionary<ActorBoneId, Vector3> IkTargets)
{
    public bool BoneOffsets { get; init; }
}

public sealed record AaaMappedFrame(ActorRootKeyframe Root, IReadOnlyList<ActorAnimationKeyframe> Animation,
    IReadOnlyList<ActorParameterKeyframe> Parameters, bool Visible, ActorWeaponVisibility? Weapons,
    NativeEyeKeyframe? Eyes, IReadOnlyList<ActorGazeKeyframe> Gaze,
    bool RigMatches, IReadOnlyDictionary<ActorBoneId, ActorBoneAdjustment> Bones, bool PoseMode,
    IReadOnlyDictionary<ActorBoneId, Vector3> IkTargets)
{
    public bool BoneOffsets { get; init; }
    public IReadOnlyList<ActorFaceOverride> FaceControls { get; init; } = [];
    public Quaternion? HeadRotation { get; init; }
    public IReadOnlyList<ActorRenderedGaze> RenderedGaze { get; init; } = [];
    public ushort? MountId { get; init; }
    internal ActorMountFrame? Mount { get; init; }
    public IReadOnlyList<AaaActiveVfx>? ActiveVfx { get; init; }
    public IReadOnlyList<ActorAnimationPhase> AnimationPhases { get; init; } = [];
    internal IReadOnlyList<AaaGaze> SharedGaze { get; init; } = [];

    internal uint RenderedGazeMask()
    {
        uint mask = HeadRotation.HasValue ? 1u << (int)ActorGazeChannel.Head : 0;
        foreach (var entry in RenderedGaze) mask |= ActorRenderedGaze.ChannelMask(entry.Joint);
        return mask;
    }
}

public static class AaaMirrorPayloads
{
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    private static readonly int FaceControlCount = Enum.GetValues<ActorFaceControl>().Length;

    public static MirrorActorProfile Profile(Guid role, string layoutId, string rigId, IReadOnlyList<ActorBoneId> bones,
        ActorAppearanceArchive appearance)
    {
        if (!appearance.IsValid) throw Invalid("Invalid AAA appearance.");
        return new MirrorActorProfile(role, layoutId, rigId, bones.Select(
            bone => new MirrorBoneId(bone.Name, bone.Partial, (MirrorBoneSlot)bone.Slot)).ToArray(),
            JsonSerializer.SerializeToElement(appearance, Json));
    }

    public static ActorAppearanceArchive ReadAppearance(MirrorActorProfile profile) => ReadAppearance(profile.Appearance);

    internal static ActorAppearanceArchive ReadAppearance(JsonElement appearance)
    {
        if (appearance.ValueKind != JsonValueKind.Object ||
            !appearance.TryGetProperty("Character", out var character) || character.ValueKind != JsonValueKind.Object ||
            appearance.Deserialize<ActorAppearanceArchive>(Json) is not { IsValid: true } archive)
            throw Invalid("Invalid AAA appearance.");
        return archive;
    }

    public static MirrorActorFrame Frame(MirrorActorProfile profile, ActorRootKeyframe root,
        IReadOnlyList<ActorAnimationKeyframe> animation, AaaLiveEffects effects, bool poseMode = false,
        bool hasBoneEdits = false, Func<AaaPoseEdits>? readPoseEdits = null, IReadOnlyList<ActorAnimationPhase>? animationPhases = null)
    {
        ValidateAnimation(animation);
        ValidateAnimationPhases(animation, animationPhases);
        ValidateEffects(effects);
        IReadOnlyList<MirrorBoneSample> samples = [];
        IReadOnlyList<MirrorIkTarget> targets = [];
        bool boneOffsets = false;
        if (poseMode && hasBoneEdits)
        {
            ArgumentNullException.ThrowIfNull(readPoseEdits);
            var edits = readPoseEdits();
            (samples, targets) = GetPoseInputs(profile, edits);
            boneOffsets = edits.BoneOffsets && samples.Count != 0;
        }
        return new MirrorActorFrame(profile.RoleId, new MirrorActorRoot(root.Position, root.Rotation, root.ModelRotation),
            samples, JsonSerializer.SerializeToElement(new AnimationState(animation, animationPhases is { Count: > 0 } ? animationPhases : null), Json),
            JsonSerializer.SerializeToElement(effects, Json)) { PoseMode = poseMode, BoneOffsets = boneOffsets, IkTargets = targets };
    }

    public static MirrorActorFrame FrameFromEditor(MirrorActorProfile profile, ActorRootKeyframe root,
        IReadOnlyList<ActorAnimationKeyframe> animation, AaaLiveEffects effects, TimelineController editor,
        TimelineActorEntity actor, bool poseMode, IReadOnlyList<ActorAnimationPhase>? animationPhases = null,
        IReadOnlyList<ActorFaceOverride>? faceControls = null)
    {
        var face = faceControls ?? editor.ReadAuthoredFaceControls(actor);
        return Frame(profile, root, animation, effects with { FaceControls = face.Count == 0 ? null : face }, poseMode,
            poseMode && profile.Bones.Count > 0 && editor.HasAuthoredPoseEdits(actor),
            () => ReadEdits(editor, actor), animationPhases);
    }

    private static AaaPoseEdits ReadEdits(TimelineController editor, TimelineActorEntity actor)
    {
        var (bones, targets, offsets) = editor.ReadAuthoredPoseEdits(actor);
        return new AaaPoseEdits(bones, targets) { BoneOffsets = offsets };
    }

    private static (IReadOnlyList<MirrorBoneSample>, IReadOnlyList<MirrorIkTarget>) GetPoseInputs(
        MirrorActorProfile profile, AaaPoseEdits edits)
    {
        var rig = profile.Bones.Select(ToAaaBone).ToArray();
        var known = rig.ToHashSet();
        if (edits.Bones.Keys.Concat(edits.IkTargets.Keys).Any(bone => !known.Contains(bone)))
            throw Invalid("A pose input is absent from the declared rig.");
        var samples = new List<MirrorBoneSample>();
        var targets = new List<MirrorIkTarget>();
        for (int index = 0; index < rig.Length; index++)
        {
            if (edits.Bones.TryGetValue(rig[index], out var bone) &&
                (bone.Position.HasValue || bone.Rotation.HasValue || bone.Scale.HasValue))
                samples.Add(new MirrorBoneSample(checked((ushort)index), bone.Position, bone.Rotation, bone.Scale));
            if (edits.IkTargets.TryGetValue(rig[index], out var position))
                targets.Add(new MirrorIkTarget(checked((ushort)index), position));
        }
        return (samples.AsReadOnly(), targets.AsReadOnly());
    }

    internal static (IReadOnlyList<ActorAnimationKeyframe> Clips, IReadOnlyList<ActorAnimationPhase> Phases)
        ReadAnimationState(MirrorActorFrame frame)
    {
        var playback = frame.Animation.Deserialize<AnimationState>(Json) ?? throw Invalid("Missing AAA animation state.");
        var animations = playback.Clips ?? throw Invalid("Missing AAA animation slots.");
        ValidateAnimation(animations);
        ValidateAnimationPhases(animations, playback.Phases);
        var phases = playback.Phases ?? [];
        if (frame.SampleTimeMs is { } captured)
        {
            if (phases.Any(phase => phase.NativeStartedAtMs is { } started && (frame.PoseMode || started > captured)))
                throw Invalid("Invalid native animation observation time.");
        }
        else if (phases.Any(phase => phase.NativeStartedAtMs.HasValue))
        {
            // A handoff baseline has no source clock. Keep its phase but retire its old occurrence identity.
            phases = phases.Select(phase => phase with { NativeStartedAtMs = null }).ToArray();
        }
        return (animations, phases);
    }

    public static AaaMappedFrame ReadFrame(MirrorActorProfile profile, MirrorActorFrame frame, string localRigId,
        Func<Guid, ulong?> resolveLookAt)
    {
        if (frame.RoleId != profile.RoleId) throw Invalid("Actor frame belongs to a different role.");
        var (animations, phases) = ReadAnimationState(frame);
        var effects = frame.Effects.Deserialize<AaaLiveEffects>(Json) ?? throw Invalid("Missing AAA effects.");
        ValidateEffects(effects);
        bool matches = string.Equals(profile.RigId, localRigId, StringComparison.Ordinal);
        var bones = new Dictionary<ActorBoneId, ActorBoneAdjustment>();
        var targets = new Dictionary<ActorBoneId, Vector3>();
        if (frame.PoseMode && matches)
        {
            foreach (var sample in frame.Bones)
            {
                if (sample.BoneIndex >= profile.Bones.Count ||
                    !bones.TryAdd(ToAaaBone(profile.Bones[sample.BoneIndex]), new(sample.Position, sample.Rotation, sample.Scale)))
                    throw Invalid("Invalid bone index for the matched rig.");
            }
            foreach (var target in frame.IkTargets)
                if (target.BoneIndex >= profile.Bones.Count ||
                    !targets.TryAdd(ToAaaBone(profile.Bones[target.BoneIndex]), target.ModelPosition))
                    throw Invalid("Invalid IK target index for the matched rig.");
        }

        return new AaaMappedFrame(new ActorRootKeyframe
        {
            Position = frame.Root.Position, Rotation = frame.Root.Yaw, ModelRotation = frame.Root.Rotation
        }, animations, effects.Parameters, effects.Visible, effects.Weapons, effects.Eyes, BindGaze(effects.Gaze, resolveLookAt), matches, bones,
            frame.PoseMode, targets)
        {
            BoneOffsets = frame.BoneOffsets, FaceControls = effects.FaceControls ?? [], ActiveVfx = effects.ActiveVfx, MountId = effects.MountId,
            Mount = effects.Mount is { IsValid: true } mount && effects.MountId == mount.Id ? mount : null,
            AnimationPhases = phases, SharedGaze = effects.Gaze, HeadRotation = effects.HeadRotation,
            RenderedGaze = effects.RenderedGaze ?? [],
        };
    }

    internal static ActorGazeKeyframe[] BindGaze(IReadOnlyList<AaaGaze> gaze, Func<Guid, ulong?> resolveLookAt) => gaze.Select(channel =>
    {
        ulong id = channel.TargetRole is { } target ? resolveLookAt(target).GetValueOrDefault() : 0;
        Vector3? fallback = channel.Enabled && channel.NativeMode == 1 && id == 0
            ? channel.FallbackPosition : null;
        return new ActorGazeKeyframe
        {
            Channel = channel.Channel,
            Target = fallback ?? channel.Position,
            Enabled = channel.Enabled && (channel.NativeMode != 1 || id != 0 || fallback.HasValue),
            NativeMode = fallback.HasValue ? 3u : channel.NativeMode,
            NativeTargetId = id,
            FollowCamera = channel.FollowCamera,
        };
    }).ToArray();

    internal static IReadOnlyList<AaaGaze> ReadLatestGaze(MirrorActorFrame frame)
    {
        if (!frame.Effects.TryGetProperty(nameof(AaaLiveEffects.Gaze), out var data) || data.ValueKind != JsonValueKind.Array)
            return [];
        var gaze = data.Deserialize<AaaGaze[]>(Json) ?? [];
        if (gaze.Length > 3 || gaze.Any(channel => channel == null || !Enum.IsDefined(channel.Channel) ||
            channel.NativeMode > 3 || !Finite(channel.Position, 100_000) || !ValidRoomGazeTarget(channel) ||
            channel.FallbackPosition is { } point && !Finite(point, 100_000)))
            throw Invalid("Invalid live gaze channels.");
        return gaze;
    }

    internal static MirrorActorFrame WithoutVfx(MirrorActorFrame frame, bool world)
    {
        var effects = frame.Effects.Deserialize<AaaLiveEffects>(Json) ?? throw Invalid("Missing AAA effects.");
        var trimmed = world && effects.DutyEffects is { } duty
            ? effects with { DutyEffects = duty with { WorldVfx = null, SchedulerVfx = null, SchedulerPulses = null } }
            : effects with { ActiveVfx = [] };
        return frame with { Effects = JsonSerializer.SerializeToElement(trimmed, Json) };
    }

    internal static MirrorActorFrame WithoutSceneModels(MirrorActorFrame frame)
    {
        var effects = frame.Effects.Deserialize<AaaLiveEffects>(Json) ?? throw Invalid("Missing AAA effects.");
        return effects.DutyEffects is not { } duty ? frame : frame with
        {
            Effects = JsonSerializer.SerializeToElement(effects with { DutyEffects = duty with { SceneModels = null } }, Json)
        };
    }

    public static bool TryApplyPose(TimelineController editor, TimelineActorEntity actor, AaaMappedFrame frame) =>
        TryApplyPose(editor, actor, frame, localGazeChannels: 0);

    internal static bool TryApplyPose(TimelineController editor, TimelineActorEntity actor, AaaMappedFrame frame,
        uint localGazeChannels)
    {
        if ((!frame.PoseMode || !frame.RigMatches) && (frame.Bones.Count != 0 || frame.IkTargets.Count != 0))
            throw Invalid("Bone edits require an active pose on a compatible rig.");
        var rotations = frame.RenderedGaze.Where(item => (localGazeChannels & ActorRenderedGaze.ChannelMask(item.Joint)) == 0);
        if (frame.HeadRotation is { } head && (localGazeChannels & (1u << (int)ActorGazeChannel.Head)) == 0)
            rotations = rotations.Append(new(ActorRenderedGazeJoint.Head, head));
        return editor.TryApplyReceivedMirrorPose(actor, frame.Bones, frame.IkTargets, frame.BoneOffsets,
            frame.FaceControls, rotations.ToArray());
    }

    public static MirrorActorCue AnimationCue(Guid role, long revision, string instance, ActorAnimationKeyframe key, bool start)
    {
        ValidateAnimation([key]);
        return new MirrorActorCue(role, revision, instance, start ? MirrorActorCueKind.AnimationStart : MirrorActorCueKind.AnimationStop,
            JsonSerializer.SerializeToElement(key, Json));
    }

    internal static MirrorActorCue NativeAnimationPulse(Guid role, long revision, NativeAnimationObservations.Pulse pulse)
    {
        var clip = pulse.Clip;
        ValidateAnimation([clip]);
        // A receiver that predates this extension sees a stop for an unknown instance.
        // Updated receivers use the completion time to wait for the normal buffered start.
        if (pulse.SnapshotFallback)
            return new(role, revision, $"native-motion-end-{clip.Slot:X}-{pulse.StartedAt:X}", MirrorActorCueKind.AnimationStop,
                JsonSerializer.SerializeToElement(new
                {
                    clip.Id, clip.Time, clip.Slot, clip.ActionTimelineId, clip.Speed, clip.Interrupt, clip.Blend,
                    NativeSnapshotFallbackMs = pulse.DurationMs
                }, Json));
        return new(role, revision, $"native-motion-{clip.Slot:X}-{pulse.StartedAt:X}", MirrorActorCueKind.AnimationStart,
            JsonSerializer.SerializeToElement(new
            {
                clip.Id, clip.Time, clip.Slot, clip.ActionTimelineId, clip.Speed, clip.Interrupt, clip.Blend,
                NativePresentationMs = pulse.DurationMs
            }, Json));
    }

    internal static int? ReadNativeSnapshotFallbackMs(MirrorActorCue cue) =>
        cue.Kind == MirrorActorCueKind.AnimationStop &&
        cue.Data.TryGetProperty("NativeSnapshotFallbackMs", out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int duration) &&
        duration is >= 1 and <= NativeAnimationObservations.MaxPulseDurationMs && cue.SampleTimeMs >= duration
            ? duration : null;

    internal static int? ReadNativePresentationMs(MirrorActorCue cue)
    {
        if (!cue.Data.TryGetProperty("NativePresentationMs", out var value)) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int duration) || duration is < 1 or > 250 ||
            cue.Kind != MirrorActorCueKind.AnimationStart || !cue.SampleTimeMs.HasValue)
            throw Invalid("Invalid native animation pulse.");
        return duration;
    }

    public static ActorAnimationKeyframe ReadAnimationCue(MirrorActorCue cue)
    {
        if (cue.Kind is not (MirrorActorCueKind.AnimationStart or MirrorActorCueKind.AnimationStop))
            throw Invalid("Expected an animation cue.");
        var key = cue.Data.Deserialize<ActorAnimationKeyframe>(Json) ?? throw Invalid("Missing animation event.");
        ValidateAnimation([key]);
        if (cue.Kind == MirrorActorCueKind.AnimationStop) key.ActionTimelineId = 0;
        return key;
    }

    public static MirrorActorCue VfxCue(Guid role, long revision, string instance, ActorVfxEventKeyframe key, Guid? target, bool start)
    {
        if (!IsVfxResource(key.ResourcePath) || target == Guid.Empty || !Enum.IsDefined(key.TargetMode) ||
            (key.TargetMode == ActorVfxTargetMode.CurrentTarget) != target.HasValue)
            throw Invalid("Invalid game VFX asset key or target.");
        return VfxCue(role, revision, new(instance, key.DisplayId, key.ResourcePath, target), start, stateSequence: null);
    }

    internal static MirrorActorCue VfxCue(Guid role, long revision, AaaActiveVfx effect, bool start, long? stateSequence) =>
        new(role, revision, effect.Instance, start ? MirrorActorCueKind.VfxStart : MirrorActorCueKind.VfxStop,
            JsonSerializer.SerializeToElement(new VfxState(effect.DisplayId, effect.Asset, effect.TargetRole,
                  stateSequence, effect.NativeSelfStartedAtMs, effect.NativeStartedAtMs), Json));

    public static (ActorVfxEventKeyframe Key, Guid? TargetRole) ReadVfxCue(MirrorActorCue cue)
    {
        var (effect, _) = ReadVfxChange(cue);
        return (effect.ToKeyframe(), effect.TargetRole);
    }

    internal static (AaaActiveVfx Effect, long? StateSequence) ReadVfxChange(MirrorActorCue cue)
    {
        if (cue.Kind is not (MirrorActorCueKind.VfxStart or MirrorActorCueKind.VfxStop) ||
            cue.Data.Deserialize<VfxState>(Json) is not { } value || !IsVfxResource(value.Asset) || value.TargetRole == Guid.Empty ||
            value.StateSequence is <= 0)
            throw Invalid("Invalid game VFX cue.");
        var nativeTime = value.TargetRole == null && value.NativeSelfStartedAtMs is >= 0 and <= 50_000_000_000_000L
            ? value.NativeSelfStartedAtMs : null;
        return (new(cue.Instance, value.DisplayId, value.Asset, value.TargetRole)
            {
                NativeSelfStartedAtMs = nativeTime,
                NativeStartedAtMs = value.NativeStartedAtMs is >= 0 and <= 50_000_000_000_000L
                    ? value.NativeStartedAtMs : null
            }, value.StateSequence);
    }

    private static void ValidateAnimation(IReadOnlyList<ActorAnimationKeyframe> animation)
    {
        if (animation.Count > 28 || animation.Any(key => key is null || key.Slot > 13 ||
            !float.IsFinite(key.Speed) || key.Speed is < 0 or > 8) ||
            animation.Select(key => (key.Slot, key.Blend)).Distinct().Count() != animation.Count)
            throw Invalid("Invalid AAA animation slots.");
    }

    private static void ValidateAnimationPhases(IReadOnlyList<ActorAnimationKeyframe> animation, IReadOnlyList<ActorAnimationPhase>? phases)
    {
        if (phases is null) return;
        if (phases.Count > animation.Count || phases.Select(phase => (phase.Slot, phase.Blend)).Distinct().Count() != phases.Count ||
            phases.Any(phase => phase.NativeStartedAtMs is < 0 or > 50_000_000_000_000L ||
                phase.NativeStartedAtMs.HasValue && phase.Blend || !float.IsFinite(phase.SourceSeconds) || phase.SourceSeconds < 0 || phase.ActionTimelineId == 0 ||
                !animation.Any(clip => clip.Slot == phase.Slot && clip.Blend == phase.Blend && clip.ActionTimelineId == phase.ActionTimelineId)))
            throw Invalid("Invalid AAA animation phase.");
    }

    private static void ValidateEffects(AaaLiveEffects effects)
    {
        if (effects.Parameters is null || effects.Parameters.Count > 5 ||
            effects.Parameters.Any(key => key is null || !ValidParameter(key)) ||
            effects.Parameters.Select(key => key.Channel).Distinct().Count() != effects.Parameters.Count ||
            effects.Gaze is null || effects.Gaze.Count > 3 ||
            effects.Gaze.Any(gaze => gaze is null || !Enum.IsDefined(gaze.Channel) || !Finite(gaze.Position, 100_000) ||
                gaze.TargetRole == Guid.Empty || gaze.NativeMode > 3 || !ValidRoomGazeTarget(gaze) ||
                gaze.FallbackPosition is { } point && !Finite(point, 100_000)) ||
            effects.Gaze.Select(gaze => gaze.Channel).Distinct().Count() != effects.Gaze.Count ||
            effects.HeadRotation is { } headRotation && headRotation.LengthSquared() is not (> .98f and < 1.02f) ||
            effects.RenderedGaze is { } rotations && (rotations.Count > 5 ||
                rotations.Any(item => !Enum.IsDefined(item.Joint) || item.Joint == ActorRenderedGazeJoint.Head ||
                    item.Rotation.LengthSquared() is not (> .98f and < 1.02f)) ||
                rotations.Select(item => item.Joint).Distinct().Count() != rotations.Count ||
                rotations.Any(item => item.Joint == ActorRenderedGazeJoint.LeftEye) !=
                rotations.Any(item => item.Joint == ActorRenderedGazeJoint.RightEye)) ||
            effects.FaceControls is { } face && (face.Count > FaceControlCount ||
                face.Any(item => !item.IsValid()) || face.Select(item => item.Control).Distinct().Count() != face.Count) ||
            effects.ActiveVfx is { } vfx && (vfx.Any(item => item is null || item.Instance is not { Length: > 0 and <= 96 } ||
                item.Instance.Any(char.IsControl) || !IsVfxResource(item.Asset) || item.TargetRole == Guid.Empty ||
                item.NativeStartedAtMs is < 0 or > 50_000_000_000_000L ||
                item.NativeSelfStartedAtMs is < 0 or > 50_000_000_000_000L ||
                item.NativeSelfStartedAtMs.HasValue && item.TargetRole.HasValue) ||
                vfx.Select(item => item.Instance).Distinct(StringComparer.Ordinal).Count() != vfx.Count) ||
            effects.Eyes is { } eyes && (!Range(eyes.LeftOpening, 100) || !Range(eyes.RightOpening, 100) ||
                (eyes.TrackingIntensity is { } intensity && !Range(intensity, 100))))
            throw Invalid("Invalid AAA actor effects.");
    }

    internal static bool ValidRoomGazeTarget(AaaGaze channel) =>
        !channel.LocalRoomTarget || channel is
            { Enabled: true, NativeMode: 1, TargetRole: { } role, FollowCamera: false, FallbackPosition: null } &&
            role != Guid.Empty;

    private static ActorBoneId ToAaaBone(MirrorBoneId bone) => new(bone.Name, bone.Partial, (ActorBoneSlot)bone.Slot);
    private static bool ValidParameter(ActorParameterKeyframe key)
    {
        var value = key.Value;
        return Finite(value, 100) && key.Channel switch
        {
            ActorParameterChannel.Wetness => Range(value.X, 10) && Range(value.Y, 10) && Range(value.Z, 10),
            ActorParameterChannel.Opacity => Range(value.X, 3),
            ActorParameterChannel.Size => value.X > 0,
            ActorParameterChannel.MainHandSize or ActorParameterChannel.OffHandSize => value.X >= 0 && value.Y >= 0 && value.Z >= 0,
            _ => false
        };
    }
    private static bool Range(float value, float max) => float.IsFinite(value) && value >= 0 && value <= max;
    internal static bool Finite(Vector3 value, float max) =>
        float.IsFinite(value.X) && Math.Abs(value.X) <= max && float.IsFinite(value.Y) && Math.Abs(value.Y) <= max &&
        float.IsFinite(value.Z) && Math.Abs(value.Z) <= max;
    internal static bool IsVfxResource(string? path) => path is { Length: > 0 and <= 512 } &&
        path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase) &&
        path.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/') &&
        path.Split('/').All(segment => segment.Length != 0 && segment is not ("." or ".."));

    private static InvalidDataException Invalid(string reason) => new(reason);
    private sealed record AnimationState(IReadOnlyList<ActorAnimationKeyframe> Clips,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ActorAnimationPhase>? Phases);
    private sealed record VfxState(uint DisplayId, string Asset, Guid? TargetRole,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? StateSequence,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NativeSelfStartedAtMs,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NativeStartedAtMs);
}
