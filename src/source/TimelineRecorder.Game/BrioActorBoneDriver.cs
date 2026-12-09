#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using TimelineRecorder.Timeline;
using RenderSkeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;

namespace TimelineRecorder.Game;

internal readonly record struct ActorBonePreview(ActorBinding Actor, ActorBoneId Bone, ActorBoneAdjustment Value,
    ActorBoneRigIdentity? Rig = null, ActorBoneAdjustment? BasePose = null, bool Additive = false,
    ActorBoneAdjustment RenderedChannels = default)
{
    internal ActorBoneAdjustment AnimationOffsets { get; init; }
    internal bool ModelSpaceRotation { get; init; }
}
internal readonly record struct ActorBoneRigIdentity(nint Skeleton, nint Rig)
{
    internal long Instance { get; init; }
}
internal readonly record struct MutedBoneLayers(ActorBinding Actor, bool Body, bool Face);
internal readonly record struct NativeCaptureBone(ActorBoneId Bone, int Partial, int Index, nint Rig, nint NameAddress);

internal interface IActorBoneDriver : IDisposable
{
    bool AllowWorldPreview { get; set; }
    bool AllowWorldMirrorFacePreview { get => false; set { } }
    bool IsGPose { get; }
    uint SceneTerritory => 0;
    string Status { get; }
    IReadOnlyList<ActorBoneId> ListBones(ActorBinding binding);
    IReadOnlyList<BoneParameterLogBone> ListCaptureBones(ActorBinding binding) =>
        ListBones(binding).Select((bone, index) => new BoneParameterLogBone
        { Index = index, NativeIndex = index, DataOffsetFloat = index * 10, Bone = bone }).ToArray();
    bool TryRead(ActorBinding binding, ActorBoneId bone, out ActorBoneAdjustment value);
    bool TryReadRenderedGaze(ActorBinding binding, ActorRenderedGazeJoint joint, out ActorBoneId bone,
        out Quaternion rotation, out ActorBoneRigIdentity rig)
    {
        bone = default;
        rotation = default;
        rig = default;
        return false;
    }
    bool TryReadUnmodified(ActorBinding binding, ActorBoneId bone, out ActorBoneAdjustment value)
    {
        value = default;
        return false;
    }
    // Drivers that retain the visible pose on a mode switch expose the same
    // channel values and references to the editor, the IK seed and baking.
    ActorBonePreview MatchPreviewForEditing(ActorBonePreview preview) => preview;
    bool ReadOverlay(ActorBinding binding, ActorBoneId? selected, List<ActorBoneMarker>? markers, out ActorBoneGizmoFrame? frame);
    bool TryReadRest(ActorBinding binding, ActorBoneId bone, out ActorBoneId match, out ActorBoneAdjustment rest);
    RemoteBoneRest? ReadRemoteBoneRest(ActorBinding binding, ActorBoneId bone) => null;
    bool TryReadFaceExpressionRace(ActorBinding binding, out ushort raceSexId, out byte faceId)
    {
        raceSexId = 0;
        faceId = 0;
        return false;
    }
    BodyIkRig? ReadBodyIkRig(ActorBinding binding) => null;
    // Solving composes the current authoring layers over the native local transforms.
    // Drivers that expose an already edited rig supply its pre-preview counterpart here.
    BodyIkRig? ReadBodyIkBaseRig(ActorBinding binding) => ReadBodyIkRig(binding);
    BodyIkRig? ReadPositionIkRig(ActorBinding binding, IReadOnlyCollection<ActorBoneId> endpoints) => ReadBodyIkBaseRig(binding);
    bool TryReadBodyIkTransform(ActorBinding binding, BodyIkRig rig, out Matrix4x4 modelToWorld)
    {
        modelToWorld = rig.ModelToWorld;
        return true;
    }
    bool TryReadBoneRigIdentity(ActorBinding binding, int partial, out ActorBoneRigIdentity identity)
    {
        identity = default;
        return true;
    }
    void Publish(ActorBonePreview[] preview);
    void PublishWorldRemotePose(ActorBonePreview[] preview) => Publish(preview);
    void Publish(ActorBonePreview[] preview, BodyIkPreview[] pins) => Publish(preview);
    void PublishPoseFrame(ActorBonePreview[] preview, BodyIkPreview[] pins, MutedBoneLayers[] muted,
        ActorBinding? recordOwner = null, float time = 0, long revision = 0)
    {
        if (recordOwner == null) Publish(preview, pins);
        else PublishPoseRecordingFrame(preview, pins, recordOwner, time, revision);
    }
    bool ReportsEvaluatedPoseSamples => false;
    void PublishPoseRecordingFrame(ActorBonePreview[] preview, BodyIkPreview[] pins, ActorBinding owner, float time, long revision) =>
        Publish(preview, pins);
    bool TryReadEvaluatedPoseSample(ActorBinding owner, out float time, out long revision, List<ActorBonePreview>? channels = null)
    {
        time = 0; revision = 0;
        return false;
    }
    BodyIkFrame? ReadBodyIkFrame(ActorBinding actor, BodyIkRig rig,
        IReadOnlyDictionary<BodyEffector, BodyIkTarget> targets) => null;
    bool BeginNativeBoneCapture(ActorBinding actor, float time, BoneParameterLogWriter writer) => false;
    string NativeBoneCaptureFailure => "";
    string NativeBoneCaptureDiagnostics => "";
    void EndNativeBoneCapture() { }
}

internal sealed unsafe partial class BrioActorBoneDriver(
    IClientState client, IObjectTable actors, ISigScanner scanner, IGameInteropProvider interop, IPluginLog log) : IActorBoneDriver
{
    private const int NativeCaptureTimingWindowSize = 512;
    private const int NativeCaptureTimingOverflowMicroseconds = 5000;
    private const double NativeCaptureDiagnosticsCacheSeconds = 0.25;
    // Stage from Brio 0.8.0.12 SkeletonService.UpdateBonePhysicsDetour.
    // CN 7.58's scheduler has a different prologue; its body calls the SDK's
    // BonePhysicsModule.CreateJobData before the skeleton is finalized.
    internal const string UpdateBonePhysicsSignature =
        "48 89 5C 24 10 48 89 6C 24 18 48 89 74 24 20 57 41 54 41 56 48 83 EC 20 48 8B 59 08 45 33 E4 48 8B E9 48 3B 59 10";
    private delegate void UpdateBonePhysics(nint context);
    private Hook<UpdateBonePhysics>? hook;
    private bool rejected, disposed;
    private readonly object gate = new();
    private readonly record struct PoseInstance(nint Actor, nint DrawObject, nint Skeleton, nint Pose, nint Rig,
        nint Bones, nint Parents, int Count, ulong ObjectId, uint EntityId, uint DataId, string? FallbackName, string? FallbackKind);
    private readonly Dictionary<(ushort Actor, int Partial), (PoseInstance Layout, ActorBoneRigIdentity Identity, Dictionary<string, int> ReadIndices)> observedRigs = new();
    private long nextRigInstance;
    private ActorBonePreview[] requested = [];
    private MutedBoneLayers[] requestedMutes = [];
    private readonly Dictionary<(ushort, ActorBoneId), Applied> mutedMatches = new();
    private bool requestedInGPose;
    private uint requestedTerritory = client.TerritoryType;
    private ActorBinding? nativeCaptureActor;
    private long nativeCaptureStartTicks;
    private long nativeCaptureLastTicks;
    private ulong nativeCaptureSequence;
    private long nativeCaptureHookCount;
    private long nativeCaptureTargetHookCount;
    private long nativeCaptureSampleCount;
    private double nativeCaptureMaximumGapSeconds;
    private readonly ushort[] nativeCaptureTimingWindow = new ushort[NativeCaptureTimingWindowSize];
    private readonly int[] nativeCaptureTimingHistogram = new int[NativeCaptureTimingOverflowMicroseconds + 1];
    private int nativeCaptureTimingIndex;
    private int nativeCaptureTimingCount;
    private long nativeCaptureDiagnosticsTicks;
    private string nativeCaptureDiagnosticsCache = "";
    private nint nativeCaptureActorAddress;
    private uint nativeCaptureTerritory;
    private nint nativeCaptureSkeleton;
    private NativeCaptureBone[]? nativeCaptureSchema;
    private ActorBoneAdjustment[]? nativeCapturePose;
    private int nativeCapturePartialCount;
    private BoneParameterLogWriter? nativeCaptureWriter;
    private string nativeCaptureFailure = "";
    private Dictionary<(ushort, ActorBoneId), Applied> previous = new();
    private Dictionary<(ushort, ActorBoneId), Applied> current = new();
    private (ActorBinding Owner, BodyIkRecordSample Sample)? requestedPoseRecord;
    private (ActorBinding Owner, BodyIkRecordSample Sample, ActorBoneRigIdentity Rig, uint Territory, bool GPose)? evaluatedPoseRecord;
    private sealed record Applied(ActorBinding Actor, uint Territory, bool InGPose, nint Address, nint Pose, nint Rig, int Index, nint LocalAddress,
        ActorBoneAdjustment Before, ActorBoneAdjustment Last, bool LinkedRoot = false,
        bool Additive = false, ActorBoneAdjustment Authored = default, ActorBoneAdjustment Reference = default,
        PoseModeMatch? ModeMatch = null,
        ActorBoneAdjustment RenderedChannels = default)
    {
        public ActorBoneRigIdentity Identity { get; init; }
    }

    private sealed record PoseModeMatch(bool Additive, ActorBoneAdjustment Authored, ActorBoneAdjustment Reference,
        ActorBoneAdjustment Correction)
    {
        public ActorBoneAdjustment For(ActorBoneAdjustment value, ActorBoneAdjustment reference) =>
            new(value.Position == Authored.Position && reference.Position == Reference.Position ? Correction.Position : null,
                SameRotation(value.Rotation, Authored.Rotation) && SameRotation(reference.Rotation, Reference.Rotation) ? Correction.Rotation : null,
                value.Scale == Authored.Scale && reference.Scale == Reference.Scale ? Correction.Scale : null);

    }

    // Havok can choose either sign for the same rotation. Keep exact comparison for all actual native motion.
    private static bool SameRotation(Quaternion? a, Quaternion? b) => a == b || a == -b;

    public bool AllowWorldPreview { get; set; }
    public bool AllowWorldMirrorFacePreview { get; set; }
    public bool IsGPose => client.IsGPosing;
    public uint SceneTerritory => client.TerritoryType;
    public string Status { get; private set; } = "";
    internal Func<bool>? CanReadDetachedScene { private get; init; }
    internal Func<ActorBinding, bool>? CanReadRemoteCarrier { private get; init; }
    private bool requestedWorldRemote;
    private bool IsWorldAvailable => !disposed && (client.IsLoggedIn || CanReadDetachedScene?.Invoke() == true);
    private bool InScene => !disposed && CanPreviewScene(client.IsGPosing, IsWorldAvailable,
        AllowWorldPreview || AllowWorldMirrorFacePreview);
    private bool CanReadPose(ActorBinding binding) => InScene ||
        (binding.LocalEntityGeneration != 0 && IsWorldAvailable && CanReadRemoteCarrier?.Invoke(binding) == true);

    internal static bool CanPreviewScene(bool inGPose, bool loggedIn, bool allowWorldPreview) =>
        inGPose || (allowWorldPreview && loggedIn);

    public void Publish(ActorBonePreview[] preview) => PublishNativePose(preview, null, []);

    public void PublishWorldRemotePose(ActorBonePreview[] preview) => PublishNativePose(preview, null, [], worldRemote: true);

    public void Publish(ActorBonePreview[] preview, BodyIkPreview[] pins) => Publish(preview);

    public bool ReportsEvaluatedPoseSamples => true;
    public void PublishPoseRecordingFrame(ActorBonePreview[] preview, BodyIkPreview[] pins, ActorBinding owner, float time, long revision) =>
        PublishNativePose(preview, (owner, new(time, revision)), []);

    public void PublishPoseFrame(ActorBonePreview[] preview, BodyIkPreview[] pins, MutedBoneLayers[] muted,
        ActorBinding? recordOwner = null, float time = 0, long revision = 0) =>
        PublishNativePose(preview, recordOwner == null ? null : (recordOwner, new(time, revision)), muted);

    private void PublishNativePose(ActorBonePreview[] preview, (ActorBinding Owner, BodyIkRecordSample Sample)? record,
        MutedBoneLayers[] muted, bool worldRemote = false)
    {
        lock (gate)
        {
            bool ready = (InScene || worldRemote && IsWorldAvailable) &&
                (preview.Length > 0 || record.HasValue) && EnsureHook();
            requestedWorldRemote = ready && worldRemote;
            QueuePoseFrame(ready ? preview : [], InScene ? muted : [], ready ? record : null);
        }
    }

    private void QueuePoseFrame(ActorBonePreview[] preview, MutedBoneLayers[] muted,
        (ActorBinding Owner, BodyIkRecordSample Sample)? record)
    {
        requestedPoseRecord = record;
        requestedInGPose = client.IsGPosing;
        requestedTerritory = client.TerritoryType;
        requested = preview;
        requestedMutes = muted;
        if (muted.Length == 0 && preview.Length == 0) mutedMatches.Clear();
    }

    public bool TryReadEvaluatedPoseSample(ActorBinding owner, out float time, out long revision, List<ActorBonePreview>? channels = null)
    {
        lock (gate)
        {
            time = 0; revision = 0;
            if (evaluatedPoseRecord is not { } frame || owner.ObjectIndex != frame.Owner.ObjectIndex ||
                frame.Territory != client.TerritoryType || frame.GPose != client.IsGPosing ||
                Resolve(owner) is not { } actor || !ActorResolver.SameLifetime(frame.Owner, actor) ||
                !TryReadBoneRigIdentity(owner, 0, out var rig) || rig != frame.Rig) return false;
            if (channels != null)
            {
                foreach (var ((slot, bone), applied) in previous)
                {
                    if (slot != owner.ObjectIndex || applied.LinkedRoot || ActorBoneLanes.For(bone) != ActorBoneLanes.Body) continue;
                    if (ResolvePreviouslyAppliedBone(bone, applied, client.TerritoryType) == null) return false;
                    channels.Add(new(owner, bone, applied.Last, applied.Identity, applied.Before));
                }
            }
            time = frame.Sample.Time;
            revision = frame.Sample.Revision;
            return true;
        }
    }

    public bool BeginNativeBoneCapture(ActorBinding binding, float time, BoneParameterLogWriter writer)
    {
        lock (gate)
        {
            EndNativeBoneCaptureCore();
            nativeCaptureFailure = "";
            if (!float.IsFinite(time) || !InScene || !EnsureHook() || Resolve(binding) is not { } actor) return false;
            var skeleton = GetSkeleton(actor);
            if (skeleton == null) return false;
            var schema = BuildNativeCaptureSchema(skeleton);
            if (schema.Length != writer.BoneCount || schema.Where((bone, index) =>
                    bone.Bone != writer.BoneMap[index].Bone || bone.Index != writer.BoneMap[index].NativeIndex).Any())
            {
                nativeCaptureFailure = "骨架索引表与录制缓存不一致。";
                return false;
            }
            nativeCaptureActor = binding;
            nativeCaptureActorAddress = actor.Address;
            nativeCaptureTerritory = client.TerritoryType;
            nativeCaptureSkeleton = (nint)skeleton;
            nativeCaptureSchema = schema;
            nativeCapturePose = new ActorBoneAdjustment[schema.Length];
            nativeCapturePartialCount = (int)skeleton->PartialSkeletonCount;
            nativeCaptureWriter = writer;
            nativeCaptureStartTicks = nativeCaptureLastTicks = Stopwatch.GetTimestamp();
            nativeCaptureSequence = 0;
            return true;
        }
    }

    private NativeCaptureBone[] BuildNativeCaptureSchema(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skeleton)
    {
        var bones = new List<NativeCaptureBone>();
        for (int partial = 0; partial < skeleton->PartialSkeletonCount; partial++)
        {
            var pose = FindPose(skeleton, partial);
            if (pose == null) continue;
            var rig = pose->Skeleton;
            for (int index = 0; index < rig->Bones.Length; index++)
            {
                if (!IsCaptureBone(skeleton, partial, pose, index)) continue;
                string? name = rig->Bones[index].Name.String;
                if (!string.IsNullOrWhiteSpace(name))
                    bones.Add(new(new(name, partial, ActorBoneSlot.Character), partial, index, (nint)rig,
                        (nint)rig->Bones[index].Name.StringAndFlag));
            }
        }
        return bones.ToArray();
    }

    public string NativeBoneCaptureFailure
    {
        get { lock (gate) return nativeCaptureFailure; }
    }

    public string NativeBoneCaptureDiagnostics
    {
        get
        {
            lock (gate)
            {
                long now = Stopwatch.GetTimestamp();
                if (!string.IsNullOrEmpty(nativeCaptureDiagnosticsCache) &&
                    now - nativeCaptureDiagnosticsTicks < Stopwatch.Frequency * NativeCaptureDiagnosticsCacheSeconds)
                    return nativeCaptureDiagnosticsCache;
                double matchRate = nativeCaptureHookCount == 0 ? 0 : nativeCaptureTargetHookCount * 100d / nativeCaptureHookCount;
                string timing = nativeCaptureTimingCount == 0
                    ? "采样耗时 p95/p99 n/a"
                    : $"采样耗时窗口 {nativeCaptureTimingCount} p95/p99 {FormatCaptureDurationPercentile(95)}/{FormatCaptureDurationPercentile(99)}us";
                nativeCaptureDiagnosticsCache = $"Hook {nativeCaptureHookCount}，目标匹配 {nativeCaptureTargetHookCount} ({matchRate:0.0}%)，样本 {nativeCaptureSampleCount}，最大样本间隔 {nativeCaptureMaximumGapSeconds:0.000}s，{timing}";
                nativeCaptureDiagnosticsTicks = now;
                return nativeCaptureDiagnosticsCache;
            }
        }
    }

    public void EndNativeBoneCapture()
    {
        lock (gate) EndNativeBoneCaptureCore();
    }

    private void EndNativeBoneCaptureCore()
    {
        nativeCaptureActor = null;
        nativeCaptureStartTicks = nativeCaptureLastTicks = 0;
        nativeCaptureSequence = 0;
        nativeCaptureHookCount = 0;
        nativeCaptureTargetHookCount = 0;
        nativeCaptureSampleCount = 0;
        nativeCaptureMaximumGapSeconds = 0;
        Array.Clear(nativeCaptureTimingWindow);
        Array.Clear(nativeCaptureTimingHistogram);
        nativeCaptureTimingIndex = nativeCaptureTimingCount = 0;
        nativeCaptureDiagnosticsTicks = 0;
        nativeCaptureDiagnosticsCache = "";
        nativeCaptureActorAddress = 0;
        nativeCaptureTerritory = 0;
        nativeCaptureSkeleton = 0;
        nativeCaptureSchema = null;
        nativeCapturePose = null;
        nativeCapturePartialCount = 0;
        nativeCaptureWriter = null;
    }

    private bool EnsureHook()
    {
        if (rejected || disposed) return false;
        if (hook != null) return true;
        try
        {
            nint update = NativeSignature.Resolve(scanner, UpdateBonePhysicsSignature, "骨骼更新");
            hook = interop.HookFromAddress<UpdateBonePhysics>(update, UpdateAfterPhysics);
            hook.Enable();
            Status = "";
            return true;
        }
        catch (Exception ex)
        {
            hook?.Dispose();
            hook = null;
            rejected = true;
            Status = ex.Message;
            log.Warning(ex, "Actor bone preview hook unavailable.");
            return false;
        }
    }

    public IReadOnlyList<ActorBoneId> ListBones(ActorBinding binding)
    {
        return ListCaptureBones(binding).Select(bone => bone.Bone).ToArray();
    }

    public IReadOnlyList<BoneParameterLogBone> ListCaptureBones(ActorBinding binding)
    {
        lock (gate)
        {
            if (!CanReadPose(binding) || Resolve(binding) is not { } actor) return [];
            var skeleton = GetSkeleton(actor);
            if (skeleton == null) return [];
            return BuildNativeCaptureSchema(skeleton).Select((bone, index) => new BoneParameterLogBone
            {
                Index = index,
                NativeIndex = bone.Index,
                DataOffsetFloat = index * 10,
                Bone = bone.Bone,
            }).ToArray();
        }
    }

    // The hand controls read the visible pose every frame. Reuse a verified index only within the same rig lifetime.
    private bool LocateReadBone(ActorBinding binding, ICharacter actor, ActorBoneId bone, out hkaPose* pose, out int index)
    {
        var skeleton = GetSkeleton(actor);
        pose = bone.Slot == ActorBoneSlot.Character ? FindPose(skeleton, bone.Partial) : null;
        index = -1;
        if (pose == null) return false;
        ObserveRig(binding, bone.Partial, actor.Address, skeleton, pose);
        var indices = observedRigs[(binding.ObjectIndex, bone.Partial)].ReadIndices;
        int preferred = indices.GetValueOrDefault(bone.Name, -1);
        if (!LocateBone(skeleton, bone, out pose, out index, preferred)) return false;
        if (preferred != index) indices[bone.Name] = index;
        return true;
    }

    public bool TryRead(ActorBinding binding, ActorBoneId bone, out ActorBoneAdjustment adjustment)
    {
        lock (gate)
        {
            adjustment = default;
            if (!CanReadPose(binding) || Resolve(binding) is not { } actor || !LocateReadBone(binding, actor, bone, out var pose, out int index)) return false;
            var local = pose->GetSyncedPoseLocalSpace();
            if (local == null || local->Data == null || index >= local->Length) return false;
            adjustment = Read(local->Data + index);
            return true;
        }
    }

    public bool TryReadRenderedGaze(ActorBinding binding, ActorRenderedGazeJoint joint, out ActorBoneId bone,
        out Quaternion rotation, out ActorBoneRigIdentity rig)
    {
        lock (gate)
        {
            bone = default;
            rotation = default;
            rig = default;
            if (disposed || (!client.IsGPosing && !IsWorldAvailable) ||
                Resolve(binding) is not { } actor) return false;
            var draw = ((Character*)actor.Address)->GameObject.DrawObject;
            if (draw == null || draw->LoadState != 3) return false;
            var skeleton = GetSkeleton(actor);
            if (skeleton == null) return false;

            bool eye = ActorRenderedGaze.ChannelFor(joint) == ActorGazeChannel.Eyes;
            string name = ActorRenderedGaze.BoneName(joint);
            // Eyes use their face-partial parent, so a moving head cannot be applied twice.
            // Spine and head use model-space orientations from the evaluated skeleton.
            for (int partial = 0; partial < (eye ? skeleton->PartialSkeletonCount : 1); partial++)
            {
                var candidate = new ActorBoneId(name, partial, ActorBoneSlot.Character);
                if (!LocateReadBone(binding, actor, candidate, out var pose, out int index)) continue;
                var evaluated = eye ? pose->GetSyncedPoseLocalSpace() : pose->GetSyncedPoseModelSpace();
                if (evaluated == null || evaluated->Data == null || index >= evaluated->Length ||
                    Read(evaluated->Data + index).Rotation is not { } value ||
                    !ActorRootKeyframe.IsValidRotation(value)) continue;
                bone = candidate;
                rotation = Quaternion.Normalize(value);
                rig = ObserveRig(binding, partial, actor.Address, skeleton, pose);
                return true;
            }
            return false;
        }
    }

    public bool TryReadUnmodified(ActorBinding binding, ActorBoneId bone, out ActorBoneAdjustment adjustment)
    {
        lock (gate)
        {
            adjustment = default;
            if (!CanReadPose(binding) || Resolve(binding) is not { } actor || !LocateReadBone(binding, actor, bone, out var pose, out int index)) return false;
            var local = pose->GetSyncedPoseLocalSpace();
            if (local == null || local->Data == null || index >= local->Length) return false;
            adjustment = Read(local->Data + index);
            adjustment = UnmodifiedLocal(binding, bone, actor, pose, adjustment, ObserveRig(binding, bone.Partial, actor.Address, GetSkeleton(actor), pose));
            return true;
        }
    }

    private ActorBoneAdjustment UnmodifiedLocal(ActorBinding binding, ActorBoneId bone, ICharacter actor,
        hkaPose* pose, ActorBoneAdjustment live, ActorBoneRigIdentity identity) =>
        previous.TryGetValue((binding.ObjectIndex, bone), out var old) && old.Address == actor.Address &&
        old.Pose == (nint)pose && old.Rig == (nint)pose->Skeleton && old.Territory == client.TerritoryType &&
        old.Identity == identity && HasAppliedStorage(pose, old) && ActorResolver.SameLifetime(old.Actor, actor)
            ? RecoverBaseline(live, old.Before, old.Last) : live;

    private static bool HasAppliedStorage(hkaPose* pose, Applied old) => pose->LocalPose.Data != null &&
        (uint)old.Index < (uint)pose->LocalPose.Length && old.LocalAddress == (nint)(pose->LocalPose.Data + old.Index);

    public ActorBonePreview MatchPreviewForEditing(ActorBonePreview preview)
    {
        lock (gate)
        {
            var key = (preview.Actor.ObjectIndex, preview.Bone);
            bool suspended = !previous.TryGetValue(key, out var old);
            if (suspended && !mutedMatches.TryGetValue(key, out old)) return preview;
            if (old == null || suspended && !ReferenceEquals(old.Actor, preview.Actor) ||
                old.ModeMatch == null && old.Additive == preview.Additive || old.LinkedRoot ||
                !InScene || old.InGPose != client.IsGPosing || old.Territory != client.TerritoryType ||
                Resolve(preview.Actor) is not { } actor || !ActorResolver.SameLifetime(old.Actor, actor) ||
                actor.Address != old.Address) return preview;
            var skeleton = GetSkeleton(actor);
            var pose = FindPose(skeleton, preview.Bone.Partial);
            if (pose == null) return preview;
            var identity = ObserveRig(preview.Actor, preview.Bone.Partial, old.Address, skeleton, pose);
            if (old.Identity != identity || !HasAppliedStorage(pose, old) ||
                preview.Rig is { } expected && expected != identity) return preview;
            var native = old.Before;
            if (old.Additive != preview.Additive && !TryReadUnmodified(preview.Actor, preview.Bone, out native)) return preview;
            var ordinary = preview.Value.Without(preview.RenderedChannels);
            var basis = preview.BasePose ?? default;
            var match = suspended ? old.ModeMatch : MatchMode(old, native, ordinary, basis, preview.Additive);
            if (suspended && match?.Additive != preview.Additive) return preview;
            if (match == null) return preview;
            var correction = match.For(ordinary, basis);
            return preview.Additive ? preview with { BasePose = basis.Overlay(correction) }
                : preview with { Value = preview.Value.Overlay(correction) };
        }
    }

    public bool TryReadBoneRigIdentity(ActorBinding binding, int partial, out ActorBoneRigIdentity identity)
    {
        lock (gate)
        {
            identity = default;
            if (!CanReadPose(binding) || Resolve(binding) is not { } actor) return false;
            var skeleton = GetSkeleton(actor);
            var pose = FindPose(skeleton, partial);
            if (pose == null) return false;
            identity = ObserveRig(binding, partial, actor.Address, skeleton, pose);
            return true;
        }
    }

    // Called under gate after resolving a live partial. A temporarily absent pose and a replacement
    // local animation buffer both preserve the gesture. An observed redraw permanently retires it.
    private ActorBoneRigIdentity ObserveRig(ActorBinding binding, int partial, nint address, RenderSkeleton* skeleton, hkaPose* pose)
    {
        var rig = pose->Skeleton;
        bool namedBinding = !ActorResolver.IsLiveId(binding.GameObjectId);
        var layout = new PoseInstance(address, (nint)((Character*)address)->GameObject.DrawObject, (nint)skeleton, (nint)pose,
            (nint)rig, (nint)rig->Bones.Data, (nint)rig->ParentIndices.Data, rig->Bones.Length,
            binding.GameObjectId, binding.EntityId, binding.DataId, namedBinding ? binding.Name : null, namedBinding ? binding.ObjectKind : null);
        var key = (binding.ObjectIndex, partial);
        if (observedRigs.TryGetValue(key, out var last) && last.Layout == layout) return last.Identity;
        var identity = new ActorBoneRigIdentity(layout.Skeleton, layout.Rig) { Instance = ++nextRigInstance };
        observedRigs[key] = (layout, identity, new(StringComparer.Ordinal));
        return identity;
    }

    public bool TryReadFaceExpressionRace(ActorBinding binding, out ushort raceSexId, out byte faceId)
    {
        lock (gate)
        {
            raceSexId = 0;
            faceId = 0;
            if (!CanReadPose(binding) || Resolve(binding) is not { } actor) return false;
            var model = GetModel(actor);
            if (model == null || model->GetModelType() != CharacterBase.ModelType.Human) return false;
            var human = (Human*)model;
            raceSexId = human->RaceSexId;
            faceId = (byte)human->Customize.Face;
            return raceSexId != 0;
        }
    }

    public bool TryReadRest(ActorBinding binding, ActorBoneId bone, out ActorBoneId match, out ActorBoneAdjustment rest)
    {
        lock (gate)
        {
            match = bone;
            rest = default;
            if (!CanReadPose(binding) || bone.Slot != ActorBoneSlot.Character || Resolve(binding) is not { } actor) return false;
            if (LocateReadBone(binding, actor, bone, out var pose, out int index)) return TryReadRestPose(pose, index, out rest);

            var skeleton = GetSkeleton(actor);
            if (skeleton == null) return false;
            hkaPose* uniquePose = null;
            int uniqueIndex = -1;
            var uniqueBone = bone;
            for (int partial = 0; partial < skeleton->PartialSkeletonCount; partial++)
            {
                if (partial == bone.Partial) continue;
                var candidate = bone with { Partial = partial };
                if (!LocateReadBone(binding, actor, candidate, out pose, out index)) continue;
                if (uniquePose != null) return false;
                uniquePose = pose;
                uniqueIndex = index;
                uniqueBone = candidate;
            }
            if (uniquePose == null || !TryReadRestPose(uniquePose, uniqueIndex, out rest)) return false;
            match = uniqueBone;
            return true;
        }
    }

    private static bool TryReadRestPose(hkaPose* pose, int index, out ActorBoneAdjustment rest)
    {
        rest = default;
        var reference = pose->Skeleton->ReferencePose;
        if (reference.Data == null || index >= reference.Length) return false;
        try
        {
            rest = Read(reference.Data + index).Normalize();
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private ICharacter? Resolve(ActorBinding binding)
    {
        if (binding.ObjectIndex == ushort.MaxValue || binding.ObjectIndex >= actors.Length ||
            actors[binding.ObjectIndex] is not ICharacter actor || !ActorResolver.SameLifetime(binding, actor) || actor.Address == 0)
            return null;
        if (binding.LocalEntityGeneration != 0 && (binding.NativeAddress != actor.Address ||
            !NativeRoomObjectIdentity.TryReadRegistered(&((Character*)actor.Address)->GameObject, out var id) ||
            id.Id != binding.GameObjectId)) return null;
        return actor;
    }

    private static CharacterBase* GetModel(ICharacter actor)
    {
        var draw = ((Character*)actor.Address)->GameObject.DrawObject;
        return draw != null && draw->Object.GetObjectType() == ObjectType.CharacterBase ? (CharacterBase*)draw : null;
    }

    private static FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* GetSkeleton(ICharacter actor) =>
        GetSkeleton(GetModel(actor));

    private static FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* GetSkeleton(CharacterBase* model)
    {
        var skeleton = model == null ? null : model->Skeleton;
        return skeleton != null && skeleton->PartialSkeletons != null && skeleton->PartialSkeletonCount is >= 1 and <= 128 ? skeleton : null;
    }

    private static hkaPose* FindPose(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skeleton, int partial)
    {
        if (skeleton == null || (uint)partial >= skeleton->PartialSkeletonCount) return null;
        for (int slot = 0; slot < 4; slot++)
        {
            var pose = skeleton->PartialSkeletons[partial].GetHavokPose(slot);
            if (pose != null && pose->Skeleton != null && pose->Skeleton->Bones.Data != null &&
                pose->Skeleton->Bones.Length is > 0 and <= 4096 && pose->Skeleton->ParentIndices.Data != null &&
                pose->Skeleton->ParentIndices.Length == pose->Skeleton->Bones.Length) return pose;
        }
        return null;
    }

    private static bool LocateBone(ICharacter actor, ActorBoneId bone, out hkaPose* pose, out int index, int preferred = -1, bool includeRoot = false)
        => LocateBone(GetSkeleton(actor), bone, out pose, out index, preferred, includeRoot);

    private static bool LocateBone(RenderSkeleton* skeleton, ActorBoneId bone, out hkaPose* pose, out int index, int preferred = -1, bool includeRoot = false)
    {
        pose = bone.Slot == ActorBoneSlot.Character ? FindPose(skeleton, bone.Partial) : null;
        index = -1;
        if (pose == null) return false;
        // IK may translate the primary Havok root when the legs and torso
        // split above the pelvis. Connected partial roots keep their own path.
        includeRoot |= bone.Partial == 0 && bone.Name is "n_root" or "n_hara" or "j_kosi";
        if (preferred >= 0 && preferred < pose->Skeleton->Bones.Length &&
            (includeRoot || IsCaptureBone(skeleton, bone.Partial, pose, preferred)) &&
            pose->Skeleton->Bones[preferred].Name.String == bone.Name)
        {
            index = preferred;
            return true;
        }
        for (int i = 0; i < pose->Skeleton->Bones.Length; i++)
            if ((includeRoot || IsCaptureBone(skeleton, bone.Partial, pose, i)) && pose->Skeleton->Bones[i].Name.String == bone.Name)
            {
                index = i;
                return true;
            }
        return false;
    }

    private static bool IsCaptureBone(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skeleton,
        int partial, hkaPose* pose, int index)
    {
        if (pose->Skeleton->ParentIndices[index] >= 0) return true;
        if (partial <= 0 || skeleton == null || skeleton->PartialSkeletons == null) return false;
        var body = FindPose(skeleton, 0);
        if (body == null) return false;
        var rig = pose->Skeleton;
        int rootCount = 0;
        for (int i = 0; i < rig->Bones.Length; i++)
            if (rig->ParentIndices[i] < 0) rootCount++;
        return ConnectedBodyJoint(body->Skeleton, &skeleton->PartialSkeletons[partial], rootCount, index,
            rig->Bones[index].Name.String ?? "") >= 0;
    }

    private void UpdateAfterPhysics(nint context)
    {
        try
        {
            lock (gate) RestoreEyelidsBeforeNativeUpdate();
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Restoring native eyelids before the skeleton update failed.");
        }

        hook!.Original(context);
        lock (gate)
        {
            bool hasPoseWork = requested.Length != 0 || requestedPoseRecord.HasValue ||
                previous.Count != 0 || weaponPoses.Count != 0 || mutedMatches.Count != 0;
            if (hasPoseWork) ApplyCurrentFrameSafely();
            if (nativeCaptureActor != null)
            {
                nativeCaptureHookCount++;
                CaptureNativePoseFrame();
            }
        }
    }

    private void CaptureNativePoseFrame()
    {
        if (nativeCaptureActor is not { } binding || nativeCaptureSchema == null || nativeCapturePose == null ||
            nativeCaptureWriter == null) return;
        long captureStarted = Stopwatch.GetTimestamp();
        try
        {
            var actor = InScene ? Resolve(binding) : null;
            var skeleton = actor == null ? null : GetSkeleton(actor);
            if (actor == null || skeleton == null || actor.Address != nativeCaptureActorAddress ||
                client.TerritoryType != nativeCaptureTerritory || (nint)skeleton != nativeCaptureSkeleton ||
                skeleton->PartialSkeletonCount != nativeCapturePartialCount)
            {
                FailNativeBoneCapture("录制期间演员、区域或骨架发生变化，缓存已停止。");
                return;
            }
            nativeCaptureTargetHookCount++;

            int schemaIndex = 0;
            for (int partial = 0; partial < nativeCapturePartialCount; partial++)
            {
                if (schemaIndex >= nativeCaptureSchema.Length || nativeCaptureSchema[schemaIndex].Partial != partial) continue;
                var pose = FindPose(skeleton, partial);
                if (pose == null || (nint)pose->Skeleton != nativeCaptureSchema[schemaIndex].Rig)
                {
                    FailNativeBoneCapture("骨架 Partial 在采样期间被替换，缓存已停止。");
                    return;
                }
                var local = pose->GetSyncedPoseLocalSpace();
                var rig = pose->Skeleton;
                if (local == null || local->Data == null || local->Length != rig->Bones.Length ||
                    rig->ParentIndices.Length != rig->Bones.Length)
                {
                    FailNativeBoneCapture("骨架 Partial 在采样时不完整，缓存已停止。");
                    return;
                }
                while (schemaIndex < nativeCaptureSchema.Length && nativeCaptureSchema[schemaIndex].Partial == partial)
                {
                    var bone = nativeCaptureSchema[schemaIndex];
                    if (bone.Index < 0 || bone.Index >= local->Length || rig->ParentIndices[bone.Index] < 0 && partial == 0 ||
                        (nint)rig->Bones[bone.Index].Name.StringAndFlag != bone.NameAddress)
                    {
                        FailNativeBoneCapture("固定骨骼索引映射在采样时失效，缓存已停止。");
                        return;
                    }
                    ActorBoneAdjustment value;
                    try { value = Read(local->Data + bone.Index).Normalize(); }
                    catch (InvalidDataException)
                    {
                        FailNativeBoneCapture($"骨骼 {bone.Bone.Name} 的局部变换无效，缓存已停止。");
                        return;
                    }
                    if (value.Position == null || value.Rotation == null || value.Scale == null)
                    {
                        FailNativeBoneCapture($"骨骼 {bone.Bone.Name} 未提供完整 P/R/S，缓存已停止。");
                        return;
                    }
                    nativeCapturePose[schemaIndex] = value;
                    schemaIndex++;
                }
            }

            if (schemaIndex != nativeCaptureSchema.Length)
            {
                FailNativeBoneCapture("骨架索引表未能完整采样，缓存已停止。");
                return;
            }

            long sampleTicks = Stopwatch.GetTimestamp();
            if (sampleTicks <= nativeCaptureLastTicks) return;
            double time = (sampleTicks - nativeCaptureStartTicks) / (double)Stopwatch.Frequency;
            if (!nativeCaptureWriter.TryAppendSample(nativeCaptureSequence, time, nativeCapturePose))
            {
                FailNativeBoneCapture(nativeCaptureWriter.Failure.Length == 0
                    ? "骨骼参数缓存采样失败。"
                    : nativeCaptureWriter.Failure);
                return;
            }
            long previousSampleTicks = nativeCaptureLastTicks;
            nativeCaptureLastTicks = sampleTicks;
            nativeCaptureSequence++;
            nativeCaptureSampleCount++;
            if (nativeCaptureSampleCount > 1)
                nativeCaptureMaximumGapSeconds = Math.Max(nativeCaptureMaximumGapSeconds,
                    (sampleTicks - previousSampleTicks) / (double)Stopwatch.Frequency);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Native actor bone capture failed.");
            FailNativeBoneCapture("原生骨骼采样失败，缓存已停止并保留。");
        }
        finally
        {
            if (nativeCaptureActor != null)
                RecordNativeCaptureDuration(Stopwatch.GetTimestamp() - captureStarted);
        }
    }

    private void RecordNativeCaptureDuration(long elapsedTicks)
    {
        long elapsedMicroseconds = Math.Max(0, elapsedTicks) * 1_000_000 / Stopwatch.Frequency;
        int bucket = (int)Math.Min(NativeCaptureTimingOverflowMicroseconds, elapsedMicroseconds);
        if (nativeCaptureTimingCount == NativeCaptureTimingWindowSize)
            nativeCaptureTimingHistogram[nativeCaptureTimingWindow[nativeCaptureTimingIndex]]--;
        else
            nativeCaptureTimingCount++;
        nativeCaptureTimingWindow[nativeCaptureTimingIndex] = (ushort)bucket;
        nativeCaptureTimingHistogram[bucket]++;
        nativeCaptureTimingIndex = (nativeCaptureTimingIndex + 1) % NativeCaptureTimingWindowSize;
    }

    private string FormatCaptureDurationPercentile(int percentile)
    {
        int rank = (nativeCaptureTimingCount * percentile + 99) / 100;
        int accumulated = 0;
        for (int bucket = 0; bucket <= NativeCaptureTimingOverflowMicroseconds; bucket++)
        {
            accumulated += nativeCaptureTimingHistogram[bucket];
            if (accumulated >= rank)
                return bucket == NativeCaptureTimingOverflowMicroseconds ? ">=5000" : bucket.ToString();
        }
        return "n/a";
    }

    private void FailNativeBoneCapture(string reason)
    {
        nativeCaptureFailure = reason;
        EndNativeBoneCaptureCore();
    }

    private void ApplyCurrentFrameSafely()
    {
        try { ApplyCurrentFrame(); }
        catch (Exception ex)
        {
            requested = [];
            RollbackCurrentPoseEdits();
            rejected = true;
            Status = "骨骼预览已停止。";
            log.Warning(ex, "Actor bone render update failed.");
        }
    }

    private void RollbackCurrentPoseEdits()
    {
        evaluatedPoseRecord = null;
        mutedMatches.Clear();
        foreach (var (key, applied) in current)
        {
            try
            {
                var local = ResolvePreviouslyAppliedBone(key.Item2, applied, applied.Territory);
                if (local != null)
                    Write(local, RestoreChannels(Read(local), applied.Before, applied.Last, default));
            }
            catch (Exception ex)
            {
                log.Warning(ex, "Rolling back a partial actor bone render update failed.");
            }
        }
        foreach (var (key, applied) in previous)
        {
            if (current.ContainsKey(key)) continue;
            try
            {
                var local = ResolvePreviouslyAppliedBone(key.Item2, applied, applied.Territory);
                if (local != null)
                    Write(local, RestoreChannels(Read(local), applied.Before, applied.Last, default));
            }
            catch (Exception ex)
            {
                log.Warning(ex, "Rolling back a previous actor bone render edit failed.");
            }
        }
        current.Clear();
        previous.Clear();
    }

    private void ApplyCurrentFrame()
    {
        current.Clear();
        uint territory = client.TerritoryType;
        if (!(InScene || requestedWorldRemote && IsWorldAvailable) ||
            requestedInGPose != client.IsGPosing || requestedTerritory != territory)
        {
            requestedWorldRemote = false;
            requested = [];
            requestedMutes = [];
            mutedMatches.Clear();
            requestedPoseRecord = null;
        }
        foreach (var item in requested)
        {
            var key = (item.Actor.ObjectIndex, item.Bone);
            previous.TryGetValue(key, out var old);
            if (Resolve(item.Actor) is not { } actor) continue;
            var skeleton = GetSkeleton(actor);
            if (!LocateBone(skeleton, item.Bone, out var pose, out int index, old?.Index ?? -1))
            {
                // A different model can omit the selected bone altogether.
                if (pose != null && item.Rig.HasValue) ObserveRig(item.Actor, item.Bone.Partial, actor.Address, skeleton, pose);
                continue;
            }
            var value = item.Value;
            var rendered = item.RenderedChannels;
            if (item.ModelSpaceRotation)
            {
                int parent = pose->Skeleton->ParentIndices[index];
                var model = pose->GetSyncedPoseModelSpace();
                if (model == null || model->Data == null || (uint)parent >= (uint)model->Length ||
                    value.Rotation is not { } head || Read(model->Data + parent).Rotation is not { } parentRotation ||
                    !TryConvertModelRotation(head, parentRotation, out var localRotation)) continue;
                value = value with { Rotation = localRotation };
                rendered = rendered with { Rotation = localRotation };
            }
            ApplyPoseEdit(key, item.Actor, actor, skeleton, pose, index, value, territory, item.BasePose, item.Additive,
                rendered: rendered, expectedRig: item.Rig, animationOffsets: item.AnimationOffsets);
        }
        RestoreUnusedPoseEdits(territory, linked: false);
        FollowConnectedPartials(territory);
        FollowPoseClothing(territory);
        RestoreUnusedPoseEdits(territory, linked: true);
        foreach (var (key, saved) in mutedMatches)
            if (!LayerStillMuted(saved, key.Item2)) mutedMatches.Remove(key);
        FollowPoseWeapons(territory);
        (previous, current) = (current, previous);
        evaluatedPoseRecord = null;
        if (requestedPoseRecord is { } record) ConfirmPoseRecordFrame(record.Owner, record.Sample);
    }

    internal static bool TryConvertModelRotation(Quaternion model, Quaternion parent, out Quaternion local)
    {
        local = default;
        if (!ActorRootKeyframe.IsValidRotation(model) || !ActorRootKeyframe.IsValidRotation(parent)) return false;
        local = Quaternion.Normalize(Quaternion.Inverse(Quaternion.Normalize(parent)) * Quaternion.Normalize(model));
        return true;
    }

    private void ConfirmPoseRecordFrame(ActorBinding owner, BodyIkRecordSample sample)
    {
        if (!TryReadBoneRigIdentity(owner, 0, out var rig)) return;
        foreach (var item in requested)
            if (item.Actor.ObjectIndex == owner.ObjectIndex && ActorBoneLanes.For(item.Bone) == ActorBoneLanes.Body &&
                (!previous.TryGetValue((owner.ObjectIndex, item.Bone), out var channel) ||
                    item.Rig is { } expected && expected != channel.Identity)) return;
        evaluatedPoseRecord = (owner, sample, rig, client.TerritoryType, client.IsGPosing);
    }

    private void ApplyPoseEdit((ushort, ActorBoneId) key, ActorBinding binding, ICharacter actor, RenderSkeleton* skeleton, hkaPose* pose, int index,
        ActorBoneAdjustment next, uint territory, ActorBoneAdjustment? basePose = null, bool additive = false,
        bool linked = false, ActorBoneAdjustment rendered = default, ActorBoneRigIdentity? expectedRig = null,
        ActorBoneAdjustment animationOffsets = default)
    {
        nint actorAddress = actor.Address;
        var identity = ObserveRig(binding, key.Item2.Partial, actorAddress, skeleton, pose);
        if (expectedRig.HasValue && expectedRig != identity) return;
        var local = pose->AccessBoneLocalSpace(index);
        if (local == null) return;
        var live = Read(local);
        bool same = previous.TryGetValue(key, out var old) && old.Territory == territory && old.Address == actorAddress &&
            old.Identity == identity && old.LocalAddress == (nint)local &&
            ActorResolver.SameLifetime(old.Actor, actor);
        var before = same ? RecoverBaseline(live, old!.Before, old.Last) : live;
        if (!animationOffsets.IsEmpty)
        {
            var offsets = ApplyRelativePose(before, animationOffsets, ActorBoneAdjustment.Identity);
            next = next.Overlay(offsets);
            rendered = rendered.Overlay(offsets);
        }
        var ordinary = next.Without(rendered);
        var reference = basePose ?? default;
        var match = same && old!.InGPose == requestedInGPose && old.LinkedRoot == linked
            ? MatchMode(old, before, ordinary, reference, additive) : null;
        if (!linked && mutedMatches.Remove(key, out var hidden) && match == null && hidden.Identity == identity &&
            hidden.Address == actorAddress && hidden.LocalAddress == (nint)local && hidden.Territory == territory &&
            hidden.InGPose == requestedInGPose && ReferenceEquals(hidden.Actor, binding) && ActorResolver.SameLifetime(hidden.Actor, actor) &&
            (ordinary.IsEmpty || hidden.ModeMatch!.Additive == additive))
            match = hidden.ModeMatch;
        var correction = match?.For(ordinary, reference) ?? default;
        var applied = additive
            ? ApplyRelativePose(before, ordinary,
                ResolveBasePose(basePose, same ? old!.Before : before, pose, index).Overlay(correction))
            : next.Overlay(correction);
        if (!additive && !linked && TryReadRestPose(pose, index, out var rest))
        {
            if (ActorFaceControls.IsEyelidBone(key.Item2))
                applied = ActorFaceControls.BlendEyelid(key.Item2, before, rest, next);
            else if (ActorFaceControls.IsEyeballBone(key.Item2))
                applied = ActorFaceControls.BlendEyeball(before, rest, next);
        }
        applied = applied.Overlay(rendered);
        if (!applied.IsEmpty)
            current[key] = new(binding, territory, requestedInGPose, actorAddress, (nint)pose, (nint)pose->Skeleton, index, (nint)local,
                before, applied, linked, additive, ordinary, reference, match, rendered) { Identity = identity };
        if (same) Write(local, RestoreChannels(live, old!.Before, old.Last, applied));
        Write(local, applied);
    }

    private static PoseModeMatch? MatchMode(Applied old, ActorBoneAdjustment native, ActorBoneAdjustment ordinary,
        ActorBoneAdjustment reference, bool additive)
    {
        if (old.Additive != additive)
        {
            var retained = old.Last.Without(old.RenderedChannels).ForChannels(ordinary);
            if (!retained.IsEmpty)
            {
                // A mode toggle and a new FK input can reach the same native tick.
                // Anchor the previous authored channels so the new input applies immediately.
                var basis = reference.Overlay(old.Reference.ForChannels(reference));
                var correction = additive ? BasePoseForOutput(native, old.Authored, retained) : retained;
                return correction.IsEmpty ? null : new(additive, old.Authored, basis, correction);
            }
        }
        if (old.ModeMatch is not { } match || !ordinary.IsEmpty && match.Additive != additive) return null;
        // Undo or a temporary Take can reveal the same underlying channel.
        // Only ordinary inputs with the matching authored value and reference consume its correction.
        return match;
    }

    private static ActorBoneAdjustment BasePoseForOutput(ActorBoneAdjustment live, ActorBoneAdjustment authored,
        ActorBoneAdjustment output)
    {
        Vector3? position = authored.Position is { } targetPosition && live.Position is { } livePosition &&
            output.Position is { } outputPosition ? livePosition + targetPosition - outputPosition : null;
        Quaternion? rotation = null;
        if (authored.Rotation is { } targetRotation && live.Rotation is { } liveRotation &&
            output.Rotation is { } outputRotation)
        {
            var desiredDelta = Quaternion.Normalize(Quaternion.Inverse(liveRotation) * outputRotation);
            rotation = Quaternion.Normalize(targetRotation * Quaternion.Inverse(desiredDelta));
        }
        Vector3? scale = null;
        if (authored.Scale is { } targetScale && live.Scale is { } liveScale && output.Scale is { } outputScale &&
            MathF.Abs(outputScale.X) > .0001f && MathF.Abs(outputScale.Y) > .0001f && MathF.Abs(outputScale.Z) > .0001f)
            scale = new(liveScale.X * targetScale.X / outputScale.X,
                liveScale.Y * targetScale.Y / outputScale.Y, liveScale.Z * targetScale.Z / outputScale.Z);
        return new(position, rotation, scale);
    }

    private static ActorBoneAdjustment ResolveBasePose(ActorBoneAdjustment? requested, ActorBoneAdjustment fallback,
        hkaPose* pose, int index)
    {
        var value = requested ?? default;
        if (TryReadRestPose(pose, index, out var rest))
            value = new(value.Position ?? rest.Position, value.Rotation ?? rest.Rotation, value.Scale ?? rest.Scale);
        return new(value.Position ?? fallback.Position, value.Rotation ?? fallback.Rotation, value.Scale ?? fallback.Scale);
    }

    internal static ActorBoneAdjustment ApplyRelativePose(ActorBoneAdjustment live, ActorBoneAdjustment authored,
        ActorBoneAdjustment reference)
    {
        Vector3? position = authored.Position is { } authoredPosition && live.Position is { } livePosition &&
            reference.Position is { } referencePosition ? livePosition + authoredPosition - referencePosition : null;
        Quaternion? rotation = null;
        if (authored.Rotation is { } authoredRotation && live.Rotation is { } liveRotation &&
            reference.Rotation is { } referenceRotation)
        {
            var delta = Quaternion.Normalize(Quaternion.Inverse(referenceRotation) * authoredRotation);
            rotation = Quaternion.Normalize(liveRotation * delta);
        }
        Vector3? scale = null;
        if (authored.Scale is { } authoredScale && live.Scale is { } liveScale && reference.Scale is { } referenceScale &&
            MathF.Abs(referenceScale.X) > .0001f && MathF.Abs(referenceScale.Y) > .0001f && MathF.Abs(referenceScale.Z) > .0001f)
            scale = new(liveScale.X * authoredScale.X / referenceScale.X,
                liveScale.Y * authoredScale.Y / referenceScale.Y, liveScale.Z * authoredScale.Z / referenceScale.Z);
        return new(position, rotation, scale);
    }

    private void RestoreEyelidsBeforeNativeUpdate()
    {
        if (previous.Count == 0) return;
        uint territory = client.TerritoryType;
        foreach (var (key, old) in previous)
        {
            if (old.LinkedRoot || (!ActorFaceControls.IsEyelidBone(key.Item2) && !ActorFaceControls.IsEyeballBone(key.Item2))) continue;
            var local = ResolvePreviouslyAppliedBone(key.Item2, old, territory);
            if (local != null) Write(local, RestoreChannels(Read(local), old.Before, old.Last, default));
            // Dictionary removal preserves the active enumerator on .NET.
            previous.Remove(key);
        }
    }

    private bool LayerStillMuted(Applied saved, ActorBoneId bone)
    {
        foreach (var mute in requestedMutes)
            if (ReferenceEquals(mute.Actor, saved.Actor) &&
                (ActorBoneLanes.For(bone) == ActorBoneLanes.Face ? mute.Face : mute.Body)) return true;
        return false;
    }

    private void RestoreUnusedPoseEdits(uint territory, bool linked)
    {
        foreach (var (key, old) in previous)
        {
            if (old.LinkedRoot != linked || current.ContainsKey(key)) continue;
            // A connected face or attachment can keep the old bytes when the same actor changes zone.
            // Allow restoration only on its original storage and only for channels AAA still owns.
            var local = ResolvePreviouslyAppliedBone(key.Item2, old, territory, releaseSameStorage: true);
            if (local == null) continue;
            Write(local, RestoreChannels(Read(local), old.Before, old.Last, default));
            // A muted lane releases every channel now. Only its mode conversion is eligible to resume.
            if (!linked && old.ModeMatch != null && old.Territory == territory && old.InGPose == requestedInGPose &&
                LayerStillMuted(old, key.Item2)) mutedMatches[key] = old;
        }
    }

    private hkQsTransformf* ResolvePreviouslyAppliedBone(ActorBoneId bone, Applied old, uint territory, bool releaseSameStorage = false)
    {
        if ((!releaseSameStorage && old.Territory != territory) || Resolve(old.Actor) is not { } actor || actor.Address != old.Address) return null;
        var skeleton = GetSkeleton(actor);
        if (!LocateBone(skeleton, bone, out var pose, out int index, old.Index, includeRoot: old.LinkedRoot) ||
            index != old.Index || ObserveRig(old.Actor, bone.Partial, old.Address, skeleton, pose) != old.Identity) return null;
        var local = pose->AccessBoneLocalSpace(index);
        return (nint)local == old.LocalAddress ? local : null;
    }

    internal static ActorBoneAdjustment RecoverBaseline(ActorBoneAdjustment live, ActorBoneAdjustment before, ActorBoneAdjustment last) =>
        new(last.Position != null && live.Position == last.Position ? before.Position : live.Position,
            last.Rotation != null && SameRotation(live.Rotation, last.Rotation) ? before.Rotation : live.Rotation,
            last.Scale != null && live.Scale == last.Scale ? before.Scale : live.Scale);

    internal static ActorBoneAdjustment RestoreChannels(ActorBoneAdjustment live, ActorBoneAdjustment before,
        ActorBoneAdjustment last, ActorBoneAdjustment next) =>
        new(next.Position == null && last.Position != null && live.Position == last.Position ? before.Position : null,
            next.Rotation == null && last.Rotation != null && SameRotation(live.Rotation, last.Rotation) ? before.Rotation : null,
            next.Scale == null && last.Scale != null && live.Scale == last.Scale ? before.Scale : null);

    internal static ActorBoneAdjustment Read(hkQsTransformf* local) =>
        new(new Vector3(local->Translation.X, local->Translation.Y, local->Translation.Z),
            new Quaternion(local->Rotation.X, local->Rotation.Y, local->Rotation.Z, local->Rotation.W),
            new Vector3(local->Scale.X, local->Scale.Y, local->Scale.Z));

    internal static void Write(hkQsTransformf* local, ActorBoneAdjustment value)
    {
        if (value.Position is { } p) { local->Translation.X = p.X; local->Translation.Y = p.Y; local->Translation.Z = p.Z; }
        if (value.Rotation is { } r) { local->Rotation.X = r.X; local->Rotation.Y = r.Y; local->Rotation.Z = r.Z; local->Rotation.W = r.W; }
        if (value.Scale is { } s) { local->Scale.X = s.X; local->Scale.Y = s.Y; local->Scale.Z = s.Z; }
    }

    public void Dispose()
    {
        lock (gate)
        {
            requested = [];
            requestedMutes = [];
            mutedMatches.Clear();
            if ((previous.Count != 0 || weaponPoses.Count != 0) && (client.IsLoggedIn || client.IsGPosing)) ApplyCurrentFrame();
            observedRigs.Clear();
            disposed = true;
        }
        hook?.Dispose();
    }
}
