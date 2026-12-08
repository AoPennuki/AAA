#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using TimelineRecorder.Entities;
using TimelineRecorder.Entities.Capabilities;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

internal enum NativeBoneArchiveImportState
{
    Recording,
    FinishingCapture,
    Converting,
    NoArchive,
    ArchiveChanged,
    SelectActor,
    WrongActor,
    PreviewDisabled,
    Verified,
    Recovered,
}

public sealed partial class TimelineController
{
    private IActorBoneDriver? boneDriver;
    private readonly Dictionary<string, BoneDraft> boneDrafts = new();
    private (bool GPose, uint Territory)? boneScene;
    private long boneSceneRevision;
    private bool previewBoneTracks;
    private bool scrubbingBoneTracks;
    private float? poseTimeBeforePassiveCursor;
    private SolvedPoseRecording? poseRecording;
    private readonly HashSet<string> completedRenderedTakeActorIds = new(StringComparer.Ordinal);
    private bool nativeBoneRecording;
    private BoneParameterLogWriter? nativeBoneRecordWriter;
    private string? nativeBoneRecordActorId;
    private ActorBinding? nativeBoneRecordBinding;
    private string? nativeBoneRecordCachePath;
    private bool nativeBoneRecordCacheHasFrames;
    private volatile NativeBoneConversion? nativeBoneConversion;
    private Task? nativeBoneRecordConversionTask;
    private CancellationTokenSource? nativeBoneRecordConversionCancellation;
    private Task? nativeBoneRecordDeleteTask;
    private int nativeBoneRecordConversionProgress;
    private string nativeBoneRecordConversionStage = string.Empty;
    private Task? nativeBoneRecordStopTask;
    private string nativeBoneRecordStatus = "";
    private long nativeBoneRecordStatusTicks;
    private float nativeBoneRecordTimelineStart;
    private float nativeBoneRecordElapsed;
    internal bool NativeBoneRecordAppendAfterExisting { get; set; }

    private readonly record struct ManualBoneEdit(ActorBoneAdjustment Value, ActorBoneRigIdentity Rig,
        ActorBoneAdjustment BasePose = default, ActorBoneAdjustment Authored = default);

    private sealed record NativeBoneFileIdentity(string Path, long Length, long CreationTimeUtcTicks,
        long LastWriteTimeUtcTicks, string Sha256)
    {
        internal static NativeBoneFileIdentity FromFile(string path, string sha256)
        {
            var info = new FileInfo(path);
            return new(info.FullName, info.Length, info.CreationTimeUtc.Ticks, info.LastWriteTimeUtc.Ticks, sha256);
        }

        internal bool MatchesFile()
        {
            try
            {
                var info = new FileInfo(Path);
                return info.Exists && info.Length == Length && info.CreationTimeUtc.Ticks == CreationTimeUtcTicks &&
                    info.LastWriteTimeUtc.Ticks == LastWriteTimeUtcTicks;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    private sealed record NativeBoneConversion(NativeBoneFileIdentity Cache, NativeBoneFileIdentity Archive, ActorBinding Binding, bool Complete);

    private sealed class BoneDraft(ActorBoneId focus, ActorBinding binding, long sceneRevision)
    {
        public ActorBoneId Focus = focus;
        public ActorBinding Binding { get; } = binding;
        public long SceneRevision { get; } = sceneRevision;
        public readonly Dictionary<ActorBoneId, ManualBoneEdit> Values = new();
        public readonly Dictionary<ActorBoneId, ActorBoneId[]> Chains = new();
        public readonly Dictionary<ActorBoneId, (ActorBoneRigIdentity Rig, Vector3 Position)> AuthoredLimbTargets = new();
        public BodyIkDraft? Body;
        public LimbIkEdit? LimbEdit;
        public FaceDraft? Face;
        public long BodyValuesRevision { get; private set; }
        public bool HasContent => Values.Count != 0 || Body != null || Face != null;

        public Dictionary<ActorBoneId, ManualBoneEdit> ValuesFor(ActorBoneId bone)
        {
            var keys = Chains.TryGetValue(bone, out var chain) ? chain : [bone];
            var result = new Dictionary<ActorBoneId, ManualBoneEdit>();
            foreach (var key in keys)
                if (Values.TryGetValue(key, out var edit)) result[key] = edit;
            return result;
        }

        public void SetValue(ActorBoneId bone, ActorBoneAdjustment value, ActorBoneRigIdentity rig, bool merge,
            ActorBoneAdjustment basePose = default, ActorBoneAdjustment authored = default)
        {
            basePose = basePose.ForChannels(value);
            if (merge && Values.TryGetValue(bone, out var previous) && previous.Rig == rig)
            {
                basePose = previous.BasePose.Without(value).Overlay(basePose);
                authored = previous.Authored.Without(value).Overlay(authored);
                value = MergeBoneChannels(previous.Value, value);
            }
            var next = new ManualBoneEdit(value, rig, basePose, authored);
            if (Values.TryGetValue(bone, out var prior) && prior == next) return;
            Values[bone] = next;
            if (ActorBoneLanes.For(bone) == ActorBoneLanes.Body) BodyValuesRevision++;
        }

        public BoneDraft Clone()
        {
            var clone = new BoneDraft(Focus, Binding, SceneRevision) { Body = Body?.Clone(), Face = Face?.Clone(), LimbEdit = LimbEdit, BodyValuesRevision = BodyValuesRevision };
            foreach (var (bone, value) in Values) clone.Values.Add(bone, value);
            foreach (var (bone, chain) in Chains) clone.Chains.Add(bone, chain);
            foreach (var (bone, target) in AuthoredLimbTargets) clone.AuthoredLimbTargets.Add(bone, target);
            return clone;
        }

        public void Remove(ActorBoneId bone)
        {
            if (Values.Remove(bone) && ActorBoneLanes.For(bone) == ActorBoneLanes.Body) BodyValuesRevision++;
            Chains.Remove(bone);
        }
    }

    private sealed record BoneDraftHistory(string RoleId, ActorBinding Binding, long SceneRevision, long EditRevision,
        BoneDraft? Draft, BodyIkConstraintMode? ConstraintMode) : EditorUndoSnapshot;
    internal int BoneDraftHistoryRevision { get; private set; }

    internal void BeginBoneDraftEdit()
    {
        if (SelectedActorWorkspaceEntry is not { } actor) return;
        PushEditorUndoSnapshot(CaptureBoneDraftHistory(actor), clearRedo: true);
    }

    private BoneDraftHistory CaptureBoneDraftHistory(TimelineActorEntity actor) =>
        BoneDraftHistoryFor(actor, boneDrafts.GetValueOrDefault(actor.Id)?.Clone());

    private BoneDraftHistory BoneDraftHistoryFor(TimelineActorEntity actor, BoneDraft? before)
    {
        long scene = ObserveBoneScene();
        return new(actor.Id, CloneBinding(actor.Binding), scene, actor.PoseEditRevision,
            before?.SceneRevision == scene ? before : null, actor.PoseConstraintMode);
    }

    internal void PausePlaybackForPoseEdit()
    {
        // While recording a performance, an edit belongs to the running take.
        if (IsActorPoseRecording || nativeBoneRecording) return;
        if (SelectedActorWorkspaceEntry is { } actor && (actor.BoneKeyPreviewTime.HasValue || HasSeparateActorTransport(actor))) return;
        PausePlayback();
    }

    private bool HasSeparateActorTransport(TimelineActorEntity actor)
    {
        if (IsDirectorPlaying || pausedPlayback?.Director == true) return false;
        bool scoped = IsActorPlaying || IsActorWorkspacePlaying || IsActorAnimationPlaying || IsMultiActorAnimationPlaying ||
            pausedPlayback is { Actor: true } or { Workspace: true } or { Animation: true } or { Multi: true } ||
            groupActorPlaybacks.Count != 0;
        return scoped && !ActorAnimationPlaybackSample(actor).Playing &&
            !((IsActorPlaying || pausedPlayback?.Actor == true) && RootPlaybackOwns(actor));
    }

    private void PreviewActorBoneKey(TimelineActorEntity actor, float actorTime, float displayTime, bool followEdit, float? exactRootTime)
    {
        var sample = ActorAnimationPlaybackSample(actor);
        if (IsRecordingPoseOf(actor)) CaptureActorPoseRecord(boundary: true);
        if (!followEdit && sample.Time != actorTime) HandPoseToPlayback(actor, sample.Timeline);
        actor.BoneKeyPreviewTime = actorTime;
        actor.RootKeyPreviewTime = exactRootTime;
        if (groupActorPlaybacks.TryGetValue(actor.Id, out var group))
        {
            group.Time = displayTime;
            group.MatchedKeyTime = actorTime;
        }
        completedRenderedTakeActorIds.Remove(actor.Id);
        ReleaseDirectorEndHolds(actor.Binding);

        DisplayActorBoneKeyTime(actorTime, displayTime, exactRootTime);
        if (ActorTimeline.Keyframes.Count > 0 && !RecordsActorRoot(actor) && IsActorTrackEnabled(actor.Id, "root") &&
            actor.TryGetCapability<PlaybackCapability>(out var playback) && playback.IsEnabled && playback.IncludeRootTimeline)
            actorDriver.TryApply(actor.Binding, TimelineMath.Sample(ActorTimeline, group != null ? ActorState.CurrentTime : ActorRootTime(actor, ActorState.CurrentTime)));
        AnimationScrubWarning = "";
        PreviewAnimationPhase(sample.Timeline, actor.Binding, actorTime, keepPoseOnSeekFailure: true);
        ApplyActorGazeAtTime(sample.Timeline, actor.Binding, actorTime);
        PublishBonePreview();
    }

    private void DisplayActorBoneKeyTime(float actorTime, float displayTime, float? exactRootTime = null)
    {
        DirectorCurrentTime = displayTime;
        ActorState.CurrentTime = ActorPreviewTime = ManualActorKeyTime = exactRootTime ?? ActorRootTimelineTimeFromDirector(displayTime);
        SetActorAnimationEditorTime(actorTime);
    }

    private void ReleaseActorBoneKeyPreview(TimelineActorEntity actor, float? nextTime = null, ActorAnimationTimeline? timeline = null)
    {
        if (actor.BoneKeyPreviewTime is not { } previous) return;
        actor.BoneKeyPreviewTime = null;
        actor.RootKeyPreviewTime = null;
        if (groupActorPlaybacks.TryGetValue(actor.Id, out var group))
        {
            group.Time = ToDirectorActorAnimationTime(previous);
            ReleaseActorKeyScrub(actor.Binding);
        }
        else ReleaseStoppedActorTransport(actor.Binding);
        if (nextTime is { } next && previous != next) HandPoseToPlayback(actor, timeline ?? actor.AnimationTimeline);
    }

    private BoneDraftHistory CaptureBoneDraftCounterpart(BoneDraftHistory history) =>
        history with
        {
            Draft = boneDrafts.GetValueOrDefault(history.RoleId)?.Clone(),
            ConstraintMode = ActorWorkspaceEntries.FirstOrDefault(actor => actor.Id == history.RoleId)?.PoseConstraintMode,
        };

    private bool RestoreBoneDraft(BoneDraftHistory history, bool clone = true)
    {
        if (history.SceneRevision != ObserveBoneScene() ||
            ActorWorkspaceEntries.FirstOrDefault(entry => entry.Id == history.RoleId) is not { } actor ||
            actor.PoseEditRevision != history.EditRevision || !SameSceneBinding(actor.Binding, history.Binding)) return false;
        actor.PoseConstraintMode = history.ConstraintMode;
        if (history.Draft is { } draft) boneDrafts[history.RoleId] = clone ? draft.Clone() : draft;
        else boneDrafts.Remove(history.RoleId);
        return true;
    }

    private void RestoreBoneDraftHistory(BoneDraftHistory history)
    {
        if (!RestoreBoneDraft(history)) return;
        BoneDraftHistoryRevision++;
        PublishBonePreview();
    }

    private void RestoreDraftsFromTimelineHistory(BoneDraftHistory[] drafts)
    {
        foreach (var draft in drafts) RestoreBoneDraft(draft);
        BoneDraftHistoryRevision++;
        PublishBonePreview();
    }

    private void EndPoseEdit(TimelineActorEntity actor, string? lane = null)
    {
        actor.PoseEditRevision++;
        if (lane == null) boneDrafts.Remove(actor.Id);
        else if (boneDrafts.TryGetValue(actor.Id, out var draft)) RemoveBoneDraftLane(actor, draft, lane);
    }

    private void EndAllPoseEdits()
    {
        poseTimeBeforePassiveCursor = null;
        foreach (var actor in ActorWorkspaceEntries)
        {
            ReleaseActorBoneKeyPreview(actor);
            actor.PoseEditRevision++;
        }
        boneDrafts.Clear();
    }

    internal void AttachActorBoneDriver(IActorBoneDriver driver)
    {
        boneDriver?.Dispose();
        boneDriver = driver;
        boneScene = null;
    }

    private long ObserveBoneScene()
    {
        var scene = (IsBoneEditInGPose, boneDriver?.SceneTerritory ?? 0);
        if (scene != boneScene)
        {
            boneScene = scene;
            boneSceneRevision++;
            foreach (var actor in ActorWorkspaceEntries) ReleaseActorBoneKeyPreview(actor);
            boneDrafts.Clear();
            receivedMirrorPoses.Clear();
        }
        return boneSceneRevision;
    }

    internal bool IsBoneEditInGPose => boneDriver?.IsGPose == true;
    internal bool RetargetNewBoneKeys { get; set; } = true;
    internal bool AdditiveBonePose { get; private set; } = true;
    internal string BoneDriverStatus => boneDriver?.Status ?? "";

    internal void SetAdditiveBonePose(bool enabled)
    {
        if (AdditiveBonePose == enabled) return;
        AdditiveBonePose = enabled;
        PublishBonePreview();
    }
    internal bool AllowWorldBonePreview
    {
        get => boneDriver?.AllowWorldPreview == true;
        set
        {
            if (boneDriver == null) return;
            boneDriver.AllowWorldPreview = value;
            if (!value && !IsBoneEditInGPose) EndAllPoseEdits();
            PublishBonePreview();
        }
    }

    internal IReadOnlyList<ActorBoneId> ListActorBones() =>
        SelectedActorWorkspaceEntry is { } actor && boneDriver != null ? boneDriver.ListBones(actor.Binding) : [];

    internal bool TryReadSelectedActorBone(ActorBoneId bone, out ActorBoneAdjustment value)
    {
        value = default;
        return SelectedActorWorkspaceEntry is { } actor && boneDriver?.TryRead(actor.Binding, bone, out value) == true;
    }

    internal bool TryReadSelectedActorBoneUnmodified(ActorBoneId bone, out ActorBoneAdjustment value)
    {
        value = default;
        return SelectedActorWorkspaceEntry is { } actor && TryReadSelectedActorBoneUnmodified(actor.Binding, bone, out value);
    }

    private bool TryReadSelectedActorBoneUnmodified(ActorBinding actor, ActorBoneId bone,
        out ActorBoneAdjustment value)
    {
        value = default;
        if (boneDriver?.TryReadUnmodified(actor, bone, out value) == true) return true;
        return boneDriver?.TryRead(actor, bone, out value) == true;
    }

    internal bool ReadSelectedActorBoneOverlay(ActorBoneId? selected, List<ActorBoneMarker>? markers, out ActorBoneGizmoFrame? frame)
    {
        frame = null;
        return SelectedActorWorkspaceEntry is { } actor && appearanceDriver?.IsRedrawing(actor.Binding) != true &&
            boneDriver?.ReadOverlay(actor.Binding, selected, markers, out frame) == true;
    }

    internal ActorBoneAdjustment? ReadSelectedActorBoneRest(ActorBoneId bone) =>
        SelectedActorWorkspaceEntry is { } actor && boneDriver?.TryReadRest(actor.Binding, bone, out _, out var rest) == true
            ? rest : null;

    internal ActorBoneId ResolveSelectedKeyBone(ActorBoneId bone) =>
        SelectedActorWorkspaceEntry is { } actor && boneDriver?.TryReadRest(actor.Binding, bone, out var resolved, out _) == true
            ? resolved : bone;

    internal IEnumerable<ActorBoneTrack> SelectedBoneEditorTracks(ActorBoneId bone)
    {
        if (SelectedActorWorkspaceEntry is not { } actor) yield break;
        foreach (var track in ActorAnimationTimeline.BoneTracks)
        {
            if (track.RenderedCapture || track.Bone.Name != bone.Name || track.Bone.Slot != bone.Slot) continue;
            if (track.Bone == bone) yield return track;
            else if (ResolvePlaybackBone(actor.Binding, track, out var reference) == bone &&
                track.PlaybackKeys(bone, reference) is { } keys) yield return keys;
        }
    }

    private ActorBoneId ResolvePlaybackBone(ActorBinding actor, ActorBoneTrack track, out ActorBoneAdjustment? reference)
    {
        reference = null;
        if (!track.ContainsSourceRest || boneDriver == null ||
            !boneDriver.TryReadRest(actor, track.Bone, out var match, out var rest)) return track.Bone;
        reference = rest;
        return match;
    }

    private static (ActorBoneAdjustment Value, ActorBoneAdjustment BasePose) SampleOrdinaryTrack(
        ActorBoneTrack track, float time, ActorBoneId target, ActorBoneAdjustment? reference,
        ActorBoneAdjustment previous, ActorBoneAdjustment previousBase)
    {
        var keys = track.PlaybackKeys(target, reference);
        if (keys == null) return (previous, previousBase);
        var value = keys.Sample(time, reference);
        if (track.Bone != target) value = value.Without(previous);
        if (value.IsEmpty) return (previous, previousBase);
        var basis = keys.SampleBasePose(time, reference).ForChannels(value);
        return (previous.Overlay(value), previousBase.Without(value).Overlay(basis));
    }

    private ActorBoneTrack? FindBoneKeyDestination(ActorBinding binding, ActorBoneId bone, bool portable, float time)
    {
        var tracks = ActorAnimationTimeline.BoneTracks;
        var exact = tracks.FirstOrDefault(track => !track.RenderedCapture && track.Bone == bone);
        if (exact != null || !portable) return exact;
        foreach (var track in tracks)
        {
            if (track.RenderedCapture || track.Bone.Name != bone.Name || track.Bone.Slot != bone.Slot ||
                !track.ContainsSourceRest || ResolvePlaybackBone(binding, track, out _) != bone) continue;
            int near = track.FindNearestKey(time);
            if (near < 0 || track.Keyframes[near].SourceRest.HasValue) return track;
        }
        return null;
    }

    private BoneDraft GetActorBoneDraft(TimelineActorEntity actor, ActorBoneId bone, bool updateFocus = true)
    {
        var scene = ObserveBoneScene();
        if (!boneDrafts.TryGetValue(actor.Id, out var draft))
        {
            draft = new(bone, CloneBinding(actor.Binding), scene);
            boneDrafts.Add(actor.Id, draft);
        }
        if (updateFocus) draft.Focus = bone;
        return draft;
    }

    private BoneDraft? SelectedBoneDraft
    {
        get
        {
            ObserveBoneScene();
            return SelectedActorWorkspaceEntry is { } actor ? boneDrafts.GetValueOrDefault(actor.Id) : null;
        }
    }

    private bool TryReadEditableBoneRig(ActorBinding binding, int partial, out ActorBoneRigIdentity rig)
    {
        rig = default;
        return appearanceDriver?.IsRedrawing(binding) != true &&
            boneDriver?.TryReadBoneRigIdentity(binding, partial, out rig) == true;
    }

    internal bool TryReadSelectedBoneRig(ActorBoneId bone, out ActorBoneRigIdentity rig)
    {
        rig = default;
        return SelectedActorWorkspaceEntry is { } actor && TryReadEditableBoneRig(actor.Binding, bone.Partial, out rig);
    }

    private ActorBoneAdjustment ReadSelectedBoneBase(ActorBinding actor, ActorBoneId bone,
        ActorBoneRigIdentity rig, BoneDraft? draft)
    {
        if (boneDriver?.TryReadUnmodified(actor, bone, out var current) == true) return current;
        if (draft?.Body is { } body && body.NativeIdentity == rig)
        {
            foreach (var joint in body.Rig.Joints)
                if (joint.Bone == bone) return new(joint.Position, joint.Rotation, joint.Scale);
        }
        if (boneDriver?.TryRead(actor, bone, out var live) == true) return live;
        return default;
    }

    private IEnumerable<KeyValuePair<ActorBoneId, ManualBoneEdit>> CurrentManualEdits(
        ActorBinding binding, Dictionary<ActorBoneId, ManualBoneEdit> values)
    {
        if (values.Count == 0) yield break;
        var rigs = new Dictionary<int, ActorBoneRigIdentity?>();
        foreach (var edit in values)
        {
            int partial = edit.Key.Partial;
            if (!rigs.TryGetValue(partial, out var current))
            {
                current = TryReadEditableBoneRig(binding, partial, out var rig) ? rig : null;
                rigs.Add(partial, current);
            }
            if (current == edit.Value.Rig) yield return edit;
        }
    }

    internal void FocusBoneDraft(ActorBoneId bone)
    {
        if (SelectedBoneDraft is not { } draft) return;
        FinishTemporaryBodyTarget(draft, bone);
        draft.Focus = bone;
    }

    internal bool PreviewSelectedActorBone(ActorBoneId bone, ActorBoneAdjustment value, bool mergeDraft = false,
        ActorBoneRigIdentity? expectedRig = null) =>
        PreviewSelectedActorBone(bone, value, mergeDraft, expectedRig, remember: false);

    internal bool PreviewSelectedActorBone(ActorBoneId bone, ActorBoneAdjustment value, bool mergeDraft,
        ActorBoneRigIdentity? expectedRig, bool remember)
    {
        if (SelectedActorWorkspaceEntry is not { } actor) return false;
        if (value.IsEmpty)
            return (expectedRig == null || TryReadEditableBoneRig(actor.Binding, bone.Partial, out var current) && current == expectedRig)
                && ClearBoneDraft(bone, remember);
        return TryCommitBoneDraft(actor, remember, () => ApplyManualBoneEdit(actor, bone, value, mergeDraft, expectedRig));
    }

    // Solve on a working draft. The renderer and undo stack see one committed gesture even if a later read fails.
    private bool TryCommitBoneDraft(TimelineActorEntity actor, bool remember, Func<bool> edit, bool pause = false)
    {
        var before = BoneDraftHistoryFor(actor, SelectedBoneDraft);
        if (before.Draft is { } original) boneDrafts[actor.Id] = original.Clone();
        bool accepted = false;
        try { accepted = edit(); }
        catch (InvalidOperationException ex) { log.Warning(ex, "Could not finish the bone edit for actor {Role}.", actor.Id); }
        finally { if (!accepted) RestoreBoneDraft(before, clone: false); }
        if (!accepted) return false;
        if (remember) PushEditorUndoSnapshot(before, clearRedo: true);
        if (pause || (before.Draft?.Body?.Targets.Count ?? 0) > (SelectedBoneDraft?.Body?.Targets.Count ?? 0))
            PausePlaybackForPoseEdit();
        PublishBonePreview();
        return true;
    }

    private bool ApplyManualBoneEdit(TimelineActorEntity actor, ActorBoneId bone, ActorBoneAdjustment value, bool mergeDraft,
        ActorBoneRigIdentity? expectedRig, bool sameIkGesture = false)
    {
        if (TryNormalizeBoneAdjustment(value, out var normalized) &&
            TryReadEditableBoneRig(actor.Binding, bone.Partial, out var rig) && (expectedRig == null || expectedRig == rig))
        {
            var existing = SelectedBoneDraft;
            if (bone.Partial == 0 && existing?.Body is { } pinned && pinned.NativeIdentity != rig) CurrentBodyDraft(actor, existing, out _);
            if (!TryReadManualBoneBase(actor.Binding, bone, rig, normalized, out var basis)) return false;
            if (ActorBoneLanes.For(bone) == ActorBoneLanes.Body &&
                SelectedBodyIkFkEditMode == BodyIkFkEditMode.ReleaseAffectedTargets &&
                !ReleaseBodyTargetsForJoint(bone, deferPreview: true)) return false;
            var draft = GetActorBoneDraft(actor, bone);
            var edit = CaptureFkJointEdit(bone, normalized, rig);
            draft.SetValue(bone, normalized, rig, mergeDraft, basis, normalized);
            foreach (var target in draft.AuthoredLimbTargets.Keys.Where(end => end == bone ||
                draft.Chains.TryGetValue(end, out var chain) && chain.Contains(bone)).ToArray())
                draft.AuthoredLimbTargets.Remove(target);
            draft.LimbEdit = null;
            return RefreshBodyIkFromManualDraft(draft, [edit], sameIkGesture);
        }
        return false;
    }

    private bool TryReadManualBoneBase(ActorBinding actor, ActorBoneId bone, ActorBoneRigIdentity rig,
        ActorBoneAdjustment channels, out ActorBoneAdjustment basis)
    {
        return TryReadSelectedActorBoneUnmodified(actor, bone, out basis) && channels.Without(basis).IsEmpty &&
            TryNormalizeBoneAdjustment(basis, out _) && TryReadEditableBoneRig(actor, bone.Partial, out var current) && current == rig;
    }

    internal bool PreviewSelectedActorBoneChain(ActorBoneId end, Dictionary<ActorBoneId, ActorBoneAdjustment> values,
        ActorBoneRigIdentity? expectedRig = null) => PreviewSelectedActorBoneChain(end, values, expectedRig, remember: false);

    internal bool PreviewSelectedActorBoneChain(ActorBoneId end, Dictionary<ActorBoneId, ActorBoneAdjustment> values,
        ActorBoneRigIdentity? expectedRig, bool remember)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || values.Count == 0) return false;
        return TryCommitBoneDraft(actor, remember, () => ApplyManualBoneChain(actor, end, values, expectedRig));
    }

    private bool ApplyManualBoneChain(TimelineActorEntity actor, ActorBoneId end, Dictionary<ActorBoneId, ActorBoneAdjustment> values,
        ActorBoneRigIdentity? expectedRig)
    {
        var edits = new Dictionary<ActorBoneId, ManualBoneEdit>(values.Count);
        var rigs = new Dictionary<int, ActorBoneRigIdentity>();
        foreach (var (bone, value) in values)
        {
            if (value.IsEmpty || !TryNormalizeBoneAdjustment(value, out var normalized)) return false;
            if (!rigs.TryGetValue(bone.Partial, out var rig))
            {
                if (!TryReadEditableBoneRig(actor.Binding, bone.Partial, out rig)) return false;
                if (bone.Partial == end.Partial && expectedRig != null && expectedRig != rig) return false;
                rigs.Add(bone.Partial, rig);
            }
            if (!TryReadManualBoneBase(actor.Binding, bone, rig, normalized, out var basis)) return false;
            edits.Add(bone, new(normalized, rig, basis));
        }

        foreach (var bone in edits.Keys)
            if (ActorBoneLanes.For(bone) == ActorBoneLanes.Body &&
                SelectedBodyIkFkEditMode == BodyIkFkEditMode.ReleaseAffectedTargets &&
                !ReleaseBodyTargetsForJoint(bone, deferPreview: true))
                return false;

        var draft = GetActorBoneDraft(actor, end);
        var affected = edits.Select(pair => CaptureFkJointEdit(pair.Key, pair.Value.Value, pair.Value.Rig)).ToArray();
        draft.LimbEdit = null;
        draft.Chains[end] = edits.Keys.ToArray();
        foreach (var (bone, edit) in edits)
            draft.SetValue(bone, edit.Value, edit.Rig, merge: true, edit.BasePose);
        return RefreshBodyIkFromManualDraft(draft, affected);
    }

    internal bool HasSelectedActorBoneChainDraft(ActorBoneId bone) =>
        SelectedActorWorkspaceEntry is { } actor && SelectedBoneDraft is { } draft &&
        draft.Chains.ContainsKey(bone) && CurrentManualEdits(actor.Binding, draft.ValuesFor(bone)).Skip(1).Any();

    internal bool ClearBoneDraft(ActorBoneId bone, bool remember = false) => ClearBoneDraft(bone, remember, out _);

    internal bool ClearBoneDraft(ActorBoneId bone, bool remember, out bool hadPreview)
    {
        hadPreview = false;
        if (SelectedActorWorkspaceEntry is not { } actor || SelectedBoneDraft is not { } draft) return false;
        if (ActorFullBodyIk.TryEffector(bone, out var effector) &&
            draft.Body?.Targets.ContainsKey(effector) == true)
        {
            hadPreview = true;
            return ReleaseBodyTarget(effector, remember);
        }
        var values = draft.ValuesFor(bone);
        if (values.Count == 0) return false;
        hadPreview = true;
        return TryCommitBoneDraft(actor, remember, () =>
        {
            if (SelectedBoneDraft is not { } working) return false;
            foreach (var member in values.Keys) working.Remove(member);
            if (working.LimbEdit is { } limb && (limb.Bone == bone || values.ContainsKey(limb.Bone))) working.LimbEdit = null;
            // Removing an FK value exposes the underlying key or native pose. Re-solve existing
            // pins from that pose without authoring a new position or orientation for any pin.
            if (working.Body != null && !RefreshBodyIkFromManualDraft(working, values.Keys.Select(member => new FkJointEdit(member, default)).ToArray()))
                return false;
            if (!working.HasContent) boneDrafts.Remove(actor.Id);
            return true;
        });
    }

    internal bool ResetBoneDraftLane(string lane)
    {
        if (lane is not (ActorBoneLanes.Body or ActorBoneLanes.Face) ||
            SelectedActorWorkspaceEntry is not { } actor || SelectedBoneDraft is not { } draft) return false;

        bool face = lane == ActorBoneLanes.Face;
        if (!draft.Values.Keys.Any(bone => ActorBoneLanes.For(bone) == lane) &&
            (face ? draft.Face == null : draft.Body == null)) return false;

        if (!face && IsRecordingPoseOf(actor)) CaptureActorPoseRecord(boundary: true);
        BeginBoneDraftEdit();
        RemoveBoneDraftLane(actor, draft, lane);
        PublishBonePreview();
        return true;
    }

    private void RemoveBoneDraftLane(TimelineActorEntity actor, BoneDraft draft, string lane)
    {
        var bones = draft.Values.Keys.Where(bone => ActorBoneLanes.For(bone) == lane).ToArray();
        if (lane == ActorBoneLanes.Face) draft.Face = null;
        else { draft.Body = null; draft.LimbEdit = null; }
        foreach (var bone in bones) draft.Remove(bone);
        foreach (var (end, chain) in draft.Chains.ToArray())
        {
            if (ActorBoneLanes.For(end) == lane) draft.Chains.Remove(end);
            else if (chain.Any(bone => ActorBoneLanes.For(bone) == lane))
                draft.Chains[end] = chain.Where(bone => ActorBoneLanes.For(bone) != lane).ToArray();
        }
        if (!draft.HasContent) boneDrafts.Remove(actor.Id);
    }

    private static ActorBoneAdjustment MergeBoneChannels(ActorBoneAdjustment previous, ActorBoneAdjustment next) =>
        previous.Overlay(next);

    internal bool AddSelectedActorBoneKey(ActorBoneId bone, ActorBoneAdjustment value, KeyframeInterpolationMode interpolation, bool retarget = false) =>
        AddActorBoneKeyGroup(new Dictionary<ActorBoneId, ActorBoneAdjustment> { [bone] = value }, interpolation, retarget);

    internal bool IsActorPoseRecording => poseRecording != null;
    private bool IsRecordingPoseOf(TimelineActorEntity actor) => poseRecording is { } session &&
        session.Role == actor.Id && SameSceneBinding(session.Binding, actor.Binding);
    internal bool IsNativeBoneRecording => nativeBoneRecording;
    internal string NativeBoneRecordStatus => nativeBoneRecordStatus;
    internal string NativeBoneRecordCachePath => nativeBoneRecordCachePath ?? string.Empty;
    internal string NativeBoneRecordArchivePath => nativeBoneConversion?.Archive.Path ?? string.Empty;
    internal string NativeBoneRecordDiagnostics => boneDriver?.NativeBoneCaptureDiagnostics ?? string.Empty;
    internal bool IsNativeBoneRecordConversionRunning => nativeBoneRecordConversionTask?.IsCompleted == false;
    internal bool IsNativeBoneRecordCacheDeletionRunning => nativeBoneRecordDeleteTask?.IsCompleted == false;
    internal bool IsNativeBoneRecordStopFinalizing => nativeBoneRecordStopTask?.IsCompleted == false;
    internal int NativeBoneRecordConversionProgress => Volatile.Read(ref nativeBoneRecordConversionProgress);
    internal string NativeBoneRecordConversionStage => Volatile.Read(ref nativeBoneRecordConversionStage);
    internal string NativeBoneRecordCacheDirectory => Path.Combine(Path.GetDirectoryName(SceneProjectPath)!, "BoneCaptureCache");
    internal void SetNativeBoneRecordError(string message) => nativeBoneRecordStatus = message;
    internal bool CanConvertNativeBoneRecord => !nativeBoneRecording && nativeBoneRecordCacheHasFrames && nativeBoneRecordCachePath != null &&
        File.Exists(nativeBoneRecordCachePath) && nativeBoneRecordConversionTask?.IsCompleted != false &&
        nativeBoneRecordStopTask?.IsCompleted != false && !IsNativeBoneRecordCacheDeletionRunning;
    internal NativeBoneArchiveImportState NativeBoneRecordImportState
    {
        get
        {
            if (nativeBoneRecording) return NativeBoneArchiveImportState.Recording;
            if (IsNativeBoneRecordStopFinalizing) return NativeBoneArchiveImportState.FinishingCapture;
            if (IsNativeBoneRecordConversionRunning) return NativeBoneArchiveImportState.Converting;
            if (nativeBoneConversion is not { } result) return NativeBoneArchiveImportState.NoArchive;
            if (!result.Archive.MatchesFile()) return NativeBoneArchiveImportState.ArchiveChanged;
            if (SelectedActorWorkspaceEntry is not { } actor) return NativeBoneArchiveImportState.SelectActor;
            if (!SameSceneBinding(actor.Binding, result.Binding)) return NativeBoneArchiveImportState.WrongActor;
            if (!IsBoneEditInGPose && !AllowWorldBonePreview) return NativeBoneArchiveImportState.PreviewDisabled;
            return result.Complete ? NativeBoneArchiveImportState.Verified : NativeBoneArchiveImportState.Recovered;
        }
    }
    internal bool CanImportNativeBoneRecordArchive =>
        NativeBoneRecordImportState is NativeBoneArchiveImportState.Verified or NativeBoneArchiveImportState.Recovered;
    internal bool CanDeleteNativeBoneRecordCache => !nativeBoneRecording && !IsNativeBoneRecordConversionRunning &&
        !IsNativeBoneRecordCacheDeletionRunning && !IsNativeBoneRecordStopFinalizing &&
        nativeBoneRecordCachePath is { } cache && File.Exists(cache);
    internal bool NativeBoneRecordCacheVerified => nativeBoneConversion is { Complete: true } result &&
        nativeBoneRecordCachePath == result.Cache.Path && result.Cache.MatchesFile() && result.Archive.MatchesFile();
    internal bool NativeBoneRecordArchiveVerified => nativeBoneConversion is { Complete: true } result &&
        (nativeBoneRecordCachePath == null ? result.Archive.MatchesFile() : NativeBoneRecordCacheVerified);
    internal bool CanRecordNativeBoneTrack => SelectedActorWorkspaceEntry != null &&
        !IsActorPoseRecording &&
        nativeBoneRecordStopTask?.IsCompleted != false &&
        !IsNativeBoneRecordConversionRunning &&
        !IsNativeBoneRecordCacheDeletionRunning &&
        (boneDriver?.AllowWorldPreview == true || boneDriver?.IsGPose == true);
    internal bool CanRecordSolvedPose => SelectedActorWorkspaceEntry != null && !IsActorWorkspaceRecording &&
        !nativeBoneRecording &&
        (boneDriver?.AllowWorldPreview == true || boneDriver?.IsGPose == true);
    internal bool CanRecordSelectedSolvedPose => SelectedActorWorkspaceEntry != null &&
        CanRecordSolvedPose && SelectedBoneDraft is { HasContent: true } && PoseRecordBindingMatches();

    private bool PoseRecordBindingMatches() => SelectedActorWorkspaceEntry is { } actor &&
        (poseRecording is not { } owner || owner.Role == actor.Id && owner.Scene == ObserveBoneScene() &&
            SameSceneBinding(actor.Binding, owner.Binding)) &&
        (!IsActorAnimationRecording || singleAnimationRecordBinding is { } binding &&
            RecordingOwnerInEditor(singleAnimationRecordOwner, binding, actor.Binding));

    internal void StartActorPoseRecord()
    {
        if (CanRecordSelectedSolvedPose) StartSolvedPoseRecord();
    }

    internal void StartSolvedPoseRecord()
    {
        if (!CanRecordSolvedPose || IsActorPoseRecording || SelectedActorWorkspaceEntry is not { } actor || !PoseRecordBindingMatches()) return;
        CaptureCurrentEditorsToSelectedWorkspaceEntry();
        BeginTimelineEdit();
        poseRecording = new(actor.Id, CloneBinding(actor.Binding), ObserveBoneScene());
        if (boneDriver?.ReportsEvaluatedPoseSamples == true) PublishBonePreview();
        CaptureActorPoseRecord();
    }

    internal void StopActorPoseRecord()
    {
        if (!IsActorPoseRecording) return;
        if (CanRecordSelectedSolvedPose) CaptureActorPoseRecord(boundary: true);
        poseRecording = null;
    }

    private void UpdateActorPoseRecording(bool beforeClockAdvance = false)
    {
        if (!IsActorPoseRecording) return;
        if (!CanRecordSelectedSolvedPose)
        {
            StopActorPoseRecord();
            return;
        }
        CaptureActorPoseRecord(beforeClockAdvance: beforeClockAdvance);
    }

    private void CaptureEditorsBeforeActorSelection()
    {
        if (IsActorPoseRecording) CaptureActorPoseRecord(boundary: true);
        CaptureCurrentEditorsToSelectedWorkspaceEntry();
    }

    private float SolvedPoseRecordTime(float roleTime, bool playing) =>
        playing || IsDirectorPlaying || pausedPlayback?.Director == true || SelectedActorWorkspaceEntry?.BoneKeyPreviewTime != null
            ? roleTime : ActorAnimationTimeAtDisplay(DirectorCurrentTime);

    private sealed class SolvedPoseRecording(string role, ActorBinding binding, long scene)
    {
        public string Role { get; } = role;
        public ActorBinding Binding { get; } = binding;
        public long Scene { get; } = scene;
        public BodyIkRecordSample? LastKey { get; set; }
        private float? reentryTime;
        public long FirstRevision { get; private set; }
        public bool AwaitsRender { get; set; }
        private static long nextRevision;
        private BodyIkRecordSample request;
        private (BoneDraft? Draft, long ManualRevision, Dictionary<ActorBoneId, ActorBoneAdjustment>? Solution, bool Additive, bool Rendered)? input;

        public BodyIkRecordSample Request(float time, BoneDraft? draft, bool additive, bool rendered)
        {
            var current = (draft, draft?.BodyValuesRevision ?? 0, draft?.Body?.Solution, additive, rendered);
            bool rewound = time < request.Time;
            if (rewound)
            {
                LastKey = null;
                reentryTime = time;
            }
            else if (time != request.Time) reentryTime = null;
            long revision = rewound || input != current ? Interlocked.Increment(ref nextRevision) : request.Revision;
            if (rewound || input == null) FirstRevision = revision;
            input = current;
            return request = new(time, revision);
        }

        public bool ShouldCapture(BodyIkRecordSample visible, bool boundary, bool beforeClockAdvance)
        {
            if (LastKey is not { } last) return true;
            if (visible == last || visible.Time < last.Time) return false;
            if (boundary) return true;
            // An edit between ticks belongs to the next clock value. A held clock or the start of a new pass can be edited in place.
            if (visible.Time == last.Time) return !beforeClockAdvance || visible.Time == reentryTime;
            return visible.Time - last.Time >= 1f / 30f;
        }
    }

    private BodyIkRecordSample RequestPoseRecordSample(SolvedPoseRecording recording, TimelineActorEntity actor, float time) =>
        recording.Request(time, ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Body) ? SelectedBoneDraft : null,
            AdditiveBonePose, ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Rendered));

    private void CaptureActorPoseRecord(bool boundary = false, bool beforeClockAdvance = false)
    {
        if (poseRecording is not { } recording || SelectedActorWorkspaceEntry is not { } actor || !PoseRecordBindingMatches()) return;
        var sample = ActorAnimationPlaybackSample(actor);
        float time = SolvedPoseRecordTime(sample.Time, sample.Playing);
        if (!float.IsFinite(time)) return;
        var request = RequestPoseRecordSample(recording, actor, time);
        var visible = request;
        if (recording.AwaitsRender)
        {
            if (boneDriver == null || !boneDriver.TryReadEvaluatedPoseSample(actor.Binding, out float at, out long revision) ||
                revision < recording.FirstRevision || at > time) return;
            visible = new(at, revision);
        }
        if (!recording.ShouldCapture(visible, boundary, beforeClockAdvance)) return;
        if (visible != request)
        {
            // The last screen pose can predate the pending edit. Read its already applied channels together
            // before stopping or changing editors, without sending that older draft to the renderer.
            if (!boundary || boneDriver == null) return;
            var channels = new List<ActorBonePreview>();
            if (!boneDriver.TryReadEvaluatedPoseSample(actor.Binding, out float at, out long revision, channels) ||
                visible != new BodyIkRecordSample(at, revision) || channels.Count == 0) return;
            if (!AddActorBoneKeyGroup(channels.ToDictionary(item => item.Bone, item => item.Value),
                    KeyframeInterpolationMode.Smooth, RetargetNewBoneKeys, visible.Time, continuousRecording: true,
                    bakedBases: channels.ToDictionary(item => item.Bone, item => item.BasePose ?? default), bodyPoseSnapshot: true)) return;
        }
        else if (!BakeSelectedBonePose(KeyframeInterpolationMode.Smooth, visible.Time, continuousRecording: true)) return;
        recording.LastKey = visible;
    }

    internal bool StartNativeBoneRecord()
    {
        if (!CanRecordNativeBoneTrack || nativeBoneRecording || SelectedActorWorkspaceEntry is not { } actor ||
            boneDriver == null) return false;
        float time = ActorAnimationTimelineTimeFromDirector(DirectorCurrentTime);
        var bones = boneDriver.ListCaptureBones(actor.Binding);
        if (bones.Count == 0)
        {
            nativeBoneRecordStatus = "当前角色没有可记录的骨骼。";
            return false;
        }
        double existingEnd = actor.AnimationTimeline.RenderedBoneTakes.Select(static take => (double)take.EndTime)
            .Concat(actor.AnimationTimeline.BoneTracks.Where(static track => track.RenderedCapture)
                .SelectMany(static track => track.Keyframes).Select(static key => (double)key.Time))
            .DefaultIfEmpty(0).Max();
        bool hasExistingRenderedKeys = actor.AnimationTimeline.BoneTracks.Any(static track => track.RenderedCapture && track.Keyframes.Count > 0);
        double offset = NativeBoneRecordAppendAfterExisting
            ? existingEnd + (hasExistingRenderedKeys ? 1d / 60d : 0)
            : time;
        string cacheDirectory = Path.Combine(Path.GetDirectoryName(SceneProjectPath)!, "BoneCaptureCache");
        string cachePath = Path.Combine(cacheDirectory, $"bone-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.aablog");
        var header = new BoneParameterLogHeader
        {
            Binding = CloneBinding(actor.Binding),
            TakePlacement = NativeBoneRecordAppendAfterExisting ? "Append" : "Playhead",
            TimelineOffsetSeconds = offset,
            Bones = bones.Select((bone, index) => new BoneParameterLogBone
            {
                Index = index,
                NativeIndex = bone.NativeIndex,
                DataOffsetFloat = index * 10,
                Bone = bone.Bone,
            }).ToList(),
        };
        BoneParameterLogWriter writer;
        try { writer = new BoneParameterLogWriter(cachePath, header); }
        catch (Exception ex)
        {
            nativeBoneRecordStatus = "无法建立骨骼参数缓存：" + ex.Message;
            return false;
        }
        string? captureFailure = null;
        try
        {
            if (!boneDriver.BeginNativeBoneCapture(actor.Binding, time, writer))
                captureFailure = string.IsNullOrEmpty(boneDriver.NativeBoneCaptureFailure)
                    ? "无法启动骨骼参数采样。" : boneDriver.NativeBoneCaptureFailure;
        }
        catch (Exception ex) { captureFailure = "骨骼参数采集初始化失败：" + ex.Message; }
        if (captureFailure != null)
        {
            writer.AbortAsync().GetAwaiter().GetResult();
            if (nativeBoneConversion == null) nativeBoneRecordCachePath ??= writer.Path;
            nativeBoneRecordStatus = $"{captureFailure} 诊断缓存：{writer.Path}";
            return false;
        }
        nativeBoneRecordCachePath = writer.Path;
        nativeBoneRecordCacheHasFrames = false;
        nativeBoneConversion = null;
        nativeBoneRecordBinding = CloneBinding(actor.Binding);
        nativeBoneRecordActorId = actor.Id;
        nativeBoneRecordWriter = writer;
        nativeBoneRecordStatus = "";
        nativeBoneRecordStatusTicks = 0;
        nativeBoneRecordTimelineStart = time;
        nativeBoneRecordElapsed = 0;
        nativeBoneRecording = true;
        PublishBonePreview();
        nativeBoneRecordStatus = "正在记录原始骨骼参数；结果只写入外部缓存，不修改姿态轨道。";
        return true;
    }

    internal void StopNativeBoneRecord()
    {
        if (!nativeBoneRecording) return;
        UpdateNativeBoneRecording();
        if (!nativeBoneRecording) return;
        // Detaching waits for the last Hook callback, which can still report a capture failure.
        boneDriver?.EndNativeBoneCapture();
        string failure = boneDriver?.NativeBoneCaptureFailure ?? "";
        nativeBoneRecording = false;
        var writer = nativeBoneRecordWriter;
        nativeBoneRecordWriter = null;
        if (writer != null)
        {
            try
            {
                if (string.IsNullOrEmpty(failure) && writer.Failure.Length == 0)
                    writer.CompleteAsync().GetAwaiter().GetResult();
                else
                    writer.AbortAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex) { failure = string.IsNullOrEmpty(failure) ? ex.Message : failure + " " + ex.Message; }
        }
        long frames = writer?.WrittenFrames ?? 0;
        nativeBoneRecordCacheHasFrames = frames > 0;
        nativeBoneRecordStatus = string.IsNullOrEmpty(failure)
            ? frames > 0 ? $"缓存录制完成：{frames} 帧，{writer!.BoneCount} 根骨骼。{BoneCaptureGapSummary(writer)}请转换为 .garender 后导入。" : "没有取得完整骨骼帧，原始缓存已保留。"
            : $"采集已停止，保留 {frames} 个完整帧和原始缓存。{failure}";
        nativeBoneRecordActorId = null;
        nativeBoneRecordBinding = null;
        nativeBoneRecordElapsed = 0;
        PublishBonePreview();
    }

    // The UI uses this path so a slow disk cannot block the framework thread.
    // The synchronous method above remains useful for deterministic shutdown
    // and offline tests.
    internal void StopNativeBoneRecordNonBlocking()
    {
        if (!nativeBoneRecording || nativeBoneRecordStopTask?.IsCompleted == false) return;
        UpdateNativeBoneRecording();
        if (!nativeBoneRecording) return;
        // Detaching waits for the last Hook callback, which can still report a capture failure.
        boneDriver?.EndNativeBoneCapture();
        string failure = boneDriver?.NativeBoneCaptureFailure ?? "";
        nativeBoneRecording = false;
        var writer = nativeBoneRecordWriter;
        nativeBoneRecordWriter = null;
        nativeBoneRecordActorId = null;
        nativeBoneRecordBinding = null;
        nativeBoneRecordElapsed = 0;
        nativeBoneRecordStatus = "正在后台完成骨骼参数缓存，游戏线程不会等待磁盘写入。";
        Task finalizeTask = writer == null
            ? Task.CompletedTask
            : (string.IsNullOrEmpty(failure) && writer.Failure.Length == 0 ? writer.CompleteAsync() : writer.AbortAsync());
        nativeBoneRecordStopTask = finalizeTask.ContinueWith(task =>
        {
            nativeBoneRecordCacheHasFrames = writer is { WrittenFrames: > 0 };
            if (task.IsFaulted)
            {
                nativeBoneRecordStatus = "骨骼参数缓存收尾失败，原始缓存已保留：" + task.Exception?.GetBaseException().Message;
                return;
            }
            nativeBoneRecordStatus = string.IsNullOrEmpty(failure)
                ? nativeBoneRecordCacheHasFrames
                    ? $"缓存录制完成：{writer!.WrittenFrames} 帧。{BoneCaptureGapSummary(writer)}已保留原始参数缓存。"
                    : "没有取得完整骨骼帧，原始缓存已保留。"
                : $"采集已停止，保留原始参数缓存。{failure}";
        }, TaskScheduler.Default);
        PublishBonePreview();
    }

    internal void CancelNativeBoneRecord(string? reason = null, bool publishPreview = true)
    {
        if (!nativeBoneRecording) return;
        string failure = reason ?? boneDriver?.NativeBoneCaptureFailure ?? "";
        boneDriver?.EndNativeBoneCapture();
        nativeBoneRecording = false;
        var writer = nativeBoneRecordWriter;
        nativeBoneRecordWriter = null;
        nativeBoneRecordActorId = null;
        nativeBoneRecordBinding = null;
        nativeBoneRecordElapsed = 0;
        nativeBoneRecordStatus = "正在后台中止骨骼参数缓存；已采集帧会保留。";
        Task abortTask = writer?.AbortAsync() ?? Task.CompletedTask;
        nativeBoneRecordStopTask = abortTask.ContinueWith(task =>
        {
            nativeBoneRecordCacheHasFrames = writer is { WrittenFrames: > 0 };
            if (task.IsFaulted)
            {
                nativeBoneRecordStatus = "缓存中止收尾失败，已保留原始缓存：" + task.Exception?.GetBaseException().Message;
                return;
            }
            nativeBoneRecordStatus = string.IsNullOrEmpty(failure)
                ? $"录制已中止，已保留 {writer?.WrittenFrames ?? 0} 个完整帧。{BoneCaptureGapSummary(writer)}原始缓存已保留，姿态轨道未更改。"
                : $"{failure}；已停止采集并保留 {writer?.WrittenFrames ?? 0} 个完整帧。{BoneCaptureGapSummary(writer)}原始缓存已保留。";
        }, TaskScheduler.Default);
        if (publishPreview) PublishBonePreview();
    }

    private bool EndNativeBoneRecordingIfTargetChanged(bool publishPreview = true)
    {
        if (!nativeBoneRecording ||
            (SelectedActorWorkspaceEntry is { } actor && actor.Id == nativeBoneRecordActorId &&
             nativeBoneRecordBinding != null && SameSceneBinding(actor.Binding, nativeBoneRecordBinding))) return false;
        CancelNativeBoneRecord("角色已切换", publishPreview);
        return true;
    }

    private void UpdateNativeBoneRecording(float deltaSeconds = 0)
    {
        if (!nativeBoneRecording || EndNativeBoneRecordingIfTargetChanged()) return;
        if (float.IsFinite(deltaSeconds) && deltaSeconds > 0)
            nativeBoneRecordElapsed += deltaSeconds;
        float time = nativeBoneRecordTimelineStart + nativeBoneRecordElapsed;
        bool timelineBusy = IsActorRecording || IsActorWorkspaceRecording || IsActorAnimationRecording || IsCameraRecording ||
            IsDirectorPlaying || IsActorWorkspacePlaying || IsActorPlaying || IsActorAnimationPlaying ||
            IsMultiActorAnimationPlaying || IsCameraPlaying;
        if (!timelineBusy) SetDirectorRecordingDisplayTime(ToDirectorActorAnimationTime(time));
        string failure = boneDriver?.NativeBoneCaptureFailure ?? "";
        if (string.IsNullOrEmpty(failure)) failure = nativeBoneRecordWriter?.Failure ?? "";
        if (!string.IsNullOrEmpty(failure))
        {
            CancelNativeBoneRecord(failure);
            return;
        }
        long now = Stopwatch.GetTimestamp();
        if (nativeBoneRecordStatusTicks == 0 ||
            now - nativeBoneRecordStatusTicks >= Stopwatch.Frequency * 0.25)
        {
            nativeBoneRecordStatus = $"正在记录原始骨骼参数：{nativeBoneRecordElapsed:0.000}s，缓存帧 {nativeBoneRecordWriter?.WrittenFrames ?? 0}。 {NativeBoneRecordDiagnostics}";
            nativeBoneRecordStatusTicks = now;
        }
    }

    private static string BoneCaptureGapSummary(BoneParameterLogWriter? writer) =>
        writer is { TimestampGapCount: > 0 }
            ? $"检测到 {writer.TimestampGapCount} 处采样时间跳跃，最大间隔 {writer.MaximumSampleGapSeconds:0.000}s。"
            : string.Empty;

    [Obsolete("Use StartNativeBoneRecordConversion for non-blocking cache conversion.", error: true)]
    internal void ConvertNativeBoneRecordCache(string outputPath)
    {
        string cache = BeginNativeBoneConversion(outputPath);
        ConvertNativeBoneCache(cache, outputPath, CancellationToken.None, null);
    }

    private string BeginNativeBoneConversion(string outputPath)
    {
        if (!CanConvertNativeBoneRecord || nativeBoneRecordCachePath == null)
            throw new InvalidOperationException("没有可转换的骨骼参数缓存。");
        if (string.Equals(Path.GetFullPath(outputPath), Path.GetFullPath(nativeBoneRecordCachePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("输出存档路径不能覆盖原始参数缓存。");
        // Keep the currently verified result until another archive is committed and verified.
        return nativeBoneRecordCachePath;
    }

    private void ConvertNativeBoneCache(string cache, string output, CancellationToken token, Action<BoneParameterLogConversionProgress>? progress)
    {
        token.ThrowIfCancellationRequested();
        // The same read handle protects both the source digest and the decoder input.
        using var input = File.OpenRead(cache);
        var cacheIdentity = NativeBoneFileIdentity.FromFile(cache, Convert.ToHexString(SHA256.HashData(input)));
        input.Position = 0;
        var data = BoneParameterLogCodec.ConvertToGarenderForBackground(input, output, token, progress);
        var archiveIdentity = NativeBoneFileIdentity.FromFile(output, data.ArchiveSha256);
        bool complete = data.IsComplete && !data.HasTruncatedTail && !data.HasSequenceGap && !data.HasTimestampGap;
        nativeBoneConversion = new(cacheIdentity, archiveIdentity, data.Header.Binding, complete);
        if (!complete) Volatile.Write(ref nativeBoneRecordConversionStage, "恢复片段");
        nativeBoneRecordStatus = data.HasTimestampGap
            ? $"转换完成，但检测到 {data.TimestampGapCount} 处采样时间跳跃（最大 {data.MaximumTimestampGapSeconds:0.000}s），恢复存档仅供检查：{output}"
            : complete ? $"已验证 {data.FrameCount} 个参数帧并生成 .garender：{output}"
            : $"恢复了 {data.FrameCount} 个完整帧，原始日志不完整，恢复存档仅供检查：{output}";
    }

    internal void LoadNativeBoneRecordCache(string path)
    {
        if (nativeBoneRecording || IsNativeBoneRecordConversionRunning || IsNativeBoneRecordStopFinalizing ||
            IsNativeBoneRecordCacheDeletionRunning)
            throw new InvalidOperationException("请先停止当前骨骼参数录制或等待缓存转换完成。");
        string fullPath = Path.GetFullPath(path);
        using var stream = File.OpenRead(fullPath);
        var header = BoneParameterLogCodec.ReadHeaderWithFrameMarker(stream);
        nativeBoneRecordCachePath = fullPath;
        nativeBoneRecordCacheHasFrames = true;
        nativeBoneConversion = null;
        nativeBoneRecordStatus = $"已载入骨骼参数缓存头：{header.Bones.Count} 根骨骼。帧序号、完整性和尾部恢复状态将在后台转换时验证。";
    }

    internal void StartNativeBoneRecordConversion(string outputPath)
    {
        string cachePath = BeginNativeBoneConversion(outputPath);
        nativeBoneRecordStatus = "正在后台转换骨骼参数缓存，游戏线程不会执行存档转换。";
        nativeBoneRecordConversionProgress = 0;
        nativeBoneRecordConversionStage = "准备转换";
        var cancellation = new CancellationTokenSource();
        nativeBoneRecordConversionCancellation = cancellation;
        nativeBoneRecordConversionTask = Task.Run(() =>
        {
            try
            {
                ConvertNativeBoneCache(cachePath, outputPath, cancellation.Token, progress =>
                {
                    Volatile.Write(ref nativeBoneRecordConversionProgress, progress.Percent);
                    Volatile.Write(ref nativeBoneRecordConversionStage, progress.Stage);
                });
            }
            catch (OperationCanceledException)
            {
                nativeBoneRecordConversionStage = "已取消";
                nativeBoneRecordStatus = "转换已取消，原始缓存和已有目标存档均已保留。";
            }
            catch (Exception ex)
            {
                nativeBoneRecordConversionStage = "失败";
                nativeBoneRecordStatus = "转换结果验证失败，原始缓存已保留：" + ex.Message;
            }
            finally
            {
                nativeBoneRecordConversionCancellation = null;
                cancellation.Dispose();
            }
        });
    }

    internal bool CancelNativeBoneRecordConversion()
    {
        if (!IsNativeBoneRecordConversionRunning || nativeBoneRecordConversionCancellation is not { } cancellation)
            return false;
        try
        {
            cancellation.Cancel();
            return true;
        }
        catch (ObjectDisposedException) { return false; }
    }

    internal void ImportNativeBoneRecordArchive()
    {
        var state = NativeBoneRecordImportState;
        if (state == NativeBoneArchiveImportState.WrongActor)
            throw new InvalidDataException("骨骼存档来源角色与当前角色绑定不一致。请先选择同一角色或使用明确的重定向流程。");
        if (state is not (NativeBoneArchiveImportState.Verified or NativeBoneArchiveImportState.Recovered) ||
            SelectedActorWorkspaceEntry is not { } actor || nativeBoneConversion is not { } result)
            throw new InvalidOperationException("当前没有可导入的骨骼存档。");
        using var input = File.OpenRead(result.Archive.Path);
        ActorProjectFile archive;
        try
        {
            archive = TimelineIo.LoadActorProject(input, out string sha256);
            if (sha256 != result.Archive.Sha256) throw new InvalidDataException("转换存档内容已变化，请重新转换后导入。");
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
        {
            nativeBoneConversion = null;
            throw;
        }
        if (!SameSceneBinding(actor.Binding, archive.Actor.SavedBindingMetadata))
            throw new InvalidDataException("骨骼存档来源角色与当前角色绑定不一致。请先选择同一角色或使用明确的重定向流程。");
        if (string.IsNullOrWhiteSpace(archive.Actor.BoneSkeletonIdentity))
            throw new InvalidDataException("骨骼存档缺少骨架映射身份，无法安全验证当前角色骨架。");
        var currentBones = boneDriver?.ListCaptureBones(actor.Binding) ?? [];
        if (currentBones.Count == 0)
            throw new InvalidDataException("无法读取当前角色的骨架映射，骨骼存档尚未导入。");
        string currentSkeletonIdentity = BoneParameterLogCodec.ComputeSkeletonIdentity(currentBones);
        if (!string.Equals(currentSkeletonIdentity, archive.Actor.BoneSkeletonIdentity, StringComparison.Ordinal))
            throw new InvalidDataException("骨骼存档的骨架映射与当前角色不一致。请恢复录制时的模型，或使用明确的重定向流程。");
        ImportBoneLaneProject(actor.Id, result.Archive.Path, archive, ActorBoneLanes.Rendered,
            replaceLane: false, preserveImportedTimes: true);
    }

    private NativeBoneConversion? DeletionProof(bool confirmUnverified)
    {
        if (!CanDeleteNativeBoneRecordCache)
            throw new InvalidOperationException("没有可删除的骨骼参数缓存。");
        if (NativeBoneRecordCacheVerified) return nativeBoneConversion;
        if (!confirmUnverified) throw new InvalidOperationException("该缓存尚无已验证的转换存档。");
        return null;
    }

    // The warning authorizes one source as it existed when the dialog opened.
    // Hash its already-open handle off the UI thread, including when the cache has never been converted.
    internal Action PrepareNativeBoneCacheDiscard()
    {
        if (!CanDeleteNativeBoneRecordCache || nativeBoneRecordCachePath is not { } path)
            throw new InvalidOperationException("没有可删除的骨骼参数缓存。");
        var info = NativeBoneFileIdentity.FromFile(path, string.Empty);
        var source = File.OpenRead(path);
        var snapshot = Task.Run(() =>
        {
            using (source)
            {
                try { return info with { Sha256 = Convert.ToHexString(SHA256.HashData(source)) }; }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
            }
        });
        return () =>
        {
            if (!CanDeleteNativeBoneRecordCache || nativeBoneRecordCachePath != path || !info.MatchesFile())
                throw new InvalidOperationException("待删除的缓存已改变，请重新选择后确认。");
            QueueNativeBoneCacheDeletion(path, null, snapshot);
        };
    }

    private void DeleteNativeBoneCacheFile(string cache, NativeBoneConversion? proof, NativeBoneFileIdentity? confirmed = null)
    {
        // Keep the archive immutable through deletion. The source handle owns the exact verified file.
        using var archive = proof == null ? null : File.OpenRead(proof.Archive.Path);
        using (var source = BoneCaptureFiles.OpenForDeletion(cache))
        {
            if (proof != null)
            {
                if (!proof.Archive.MatchesFile() || Convert.ToHexString(SHA256.HashData(archive!)) != proof.Archive.Sha256)
                {
                    nativeBoneConversion = null;
                    throw new InvalidOperationException("转换存档已变化，原始缓存已保留，请重新转换。");
                }
                if (!proof.Cache.MatchesFile() || Convert.ToHexString(SHA256.HashData(source)) != proof.Cache.Sha256)
                {
                    nativeBoneConversion = proof with { Complete = false };
                    throw new InvalidOperationException("缓存内容与已验证存档不匹配，已取消删除；请重新转换或明确确认删除。");
                }
            }
            if (confirmed != null && (!confirmed.MatchesFile() || Convert.ToHexString(SHA256.HashData(source)) != confirmed.Sha256))
                throw new InvalidOperationException("缓存已在确认期间改变，请重新确认删除。");
            BoneCaptureFiles.SetDeleteOnClose(source.SafeFileHandle, true);
        }
        nativeBoneRecordCachePath = null;
        nativeBoneRecordCacheHasFrames = false;
        nativeBoneRecordStatus = "原始骨骼参数缓存已删除。";
    }

    internal void DeleteNativeBoneRecordCache(bool confirmUnverified = false)
    {
        var proof = DeletionProof(confirmUnverified);
        DeleteNativeBoneCacheFile(nativeBoneRecordCachePath!, proof);
    }

    internal void StartDeleteNativeBoneRecordCache(bool confirmUnverified = false)
    {
        var proof = DeletionProof(confirmUnverified);
        QueueNativeBoneCacheDeletion(nativeBoneRecordCachePath!, proof, null);
    }

    private void QueueNativeBoneCacheDeletion(string cache, NativeBoneConversion? proof, Task<NativeBoneFileIdentity?>? snapshot)
    {
        nativeBoneRecordStatus = "正在后台校验并删除原始缓存。";
        nativeBoneRecordDeleteTask = Task.Run(async () =>
        {
            try
            {
                var confirmed = snapshot == null ? null : await snapshot.ConfigureAwait(false);
                if (snapshot != null && confirmed == null) throw new IOException("无法识别待删除的原始缓存。");
                DeleteNativeBoneCacheFile(cache, proof, confirmed);
            }
            catch (Exception ex) { nativeBoneRecordStatus = "缓存删除失败，原始文件已保留：" + ex.Message; }
        });
    }

    private void SetDirectorRecordingDisplayTime(float time)
    {
        DirectorCurrentTime = Math.Max(0, time);
        SyncDirectorPlaybackClocks(DirectorCurrentTime);
        CameraState.CurrentTime = directorCameraPlaybackTime;
        CameraPreviewTime = CameraState.CurrentTime;
        ActorState.CurrentTime = directorActorRootPlaybackTime;
        ActorPreviewTime = ActorState.CurrentTime;
        ActorAnimationState.CurrentTime = directorActorAnimationPlaybackTime;
        ActorLipState.CurrentTime = directorActorAnimationPlaybackTime;
        ActorGazeState.CurrentTime = directorActorAnimationPlaybackTime;
        NativeEyeState.CurrentTime = directorActorAnimationPlaybackTime;
        ActorVfxState.CurrentTime = directorActorAnimationPlaybackTime;
        CameraDofState.CurrentTime = directorCameraPlaybackTime;
        CameraLensState.CurrentTime = CameraFovState.CurrentTime = CameraDistanceState.CurrentTime = directorCameraPlaybackTime;
        ActorWorkspaceState.CurrentTime = ActorState.CurrentTime;
    }

    internal bool HasRenderedBoneCapture => ActorAnimationTimeline.BoneTracks.Any(track => track.RenderedCapture);

    private void ClearCompletedRenderedTakeActors() => completedRenderedTakeActorIds.Clear();

    private void MarkRenderedTakesCompleted(IEnumerable<TimelineActorEntity> actors)
    {
        foreach (var actor in actors)
            if (actor.AnimationTimeline.RenderedBoneTakes.Count > 0)
                completedRenderedTakeActorIds.Add(actor.Id);
    }

    private void MarkRenderedTakesCompleted(ActorBinding binding) => SetRenderedTakesCompleted(binding, true);

    private void SetRenderedTakesCompleted(ActorBinding binding, bool completed)
    {
        foreach (var actor in ActorWorkspaceEntries)
        {
            if (!SameActorBinding(actor.Binding, binding)) continue;
            if (!completed) completedRenderedTakeActorIds.Remove(actor.Id);
            else if (actor.AnimationTimeline.RenderedBoneTakes.Count > 0) completedRenderedTakeActorIds.Add(actor.Id);
        }
    }

    internal void SetAnimationAndRootTracksEnabled(string actorId, bool enabled)
    {
        SetActorTrackEnabled(actorId, "anim", enabled);
        SetActorTrackEnabled(actorId, "blend", enabled);
        SetActorTrackEnabled(actorId, "lip", enabled);
        SetActorTrackEnabled(actorId, "root", enabled);
    }

    internal void SetEditableBoneTracksEnabled(string actorId, bool enabled)
    {
        SetActorTrackEnabled(actorId, ActorBoneLanes.Body, enabled);
        SetActorTrackEnabled(actorId, ActorBoneLanes.Face, enabled);
    }

    private bool AddActorBoneKeyGroup(IReadOnlyDictionary<ActorBoneId, ActorBoneAdjustment> values,
        KeyframeInterpolationMode interpolation, bool retarget, float? actorTime = null, bool commitFace = false,
        bool synchronizeTime = false, bool continuousRecording = false,
        IReadOnlyDictionary<ActorBoneId, ActorBoneAdjustment>? bakedBases = null, bool bodyPoseSnapshot = false)
    {
        if (SelectedActorWorkspaceEntry is not { } selectedActor || IsActorWorkspaceRecording ||
            IsActorAnimationRecording && !continuousRecording || values.Count == 0)
            return false;

        var edits = new List<(ActorBoneId Bone, ActorBoneAdjustment Value, ActorBoneAdjustment? Reference,
            ActorBoneAdjustment BasePose)>(values.Count);
        foreach (var (bone, value) in values)
        {
            if (value.IsEmpty || string.IsNullOrEmpty(bone.Name) || !TryNormalizeBoneAdjustment(value, out var normalized)) return false;
            var rest = retarget ? ReadSelectedActorBoneRest(bone) : null;
            if (retarget && rest == null) return false;
            var basePose = bakedBases != null && bakedBases.TryGetValue(bone, out var baked) ? baked :
                TryReadSelectedBoneRig(bone, out var rig)
                ? ReadSelectedBoneBase(selectedActor.Binding, bone, rig, SelectedBoneDraft)
                : TryReadSelectedActorBoneUnmodified(selectedActor.Binding, bone, out var native) ? native : rest ?? default;
            edits.Add((bone, normalized, rest, basePose));
        }

        var sample = ActorAnimationPlaybackSample(selectedActor);
        float time = actorTime ?? sample.Time;
        if (!float.IsFinite(time)) return false;
        if (synchronizeTime)
        {
            float nearest = ActorBoneTrack.KeyMergeTolerance;
            float requested = time;
            foreach (var track in ActorAnimationTimeline.BoneTracks)
            {
                if (ActorBoneLanes.For(track) != ActorBoneLanes.Body) continue;
                int index = track.FindNearestKey(requested);
                if (index < 0) continue;
                float candidate = track.Keyframes[index].Time;
                float distance = Math.Abs(candidate - requested);
                if (distance > nearest || distance == nearest && candidate >= time) continue;
                nearest = distance;
                time = candidate;
                if (time == requested) break;
            }
        }
        var changes = continuousRecording ? null : new List<BoneKeyChange>(edits.Count);
        foreach (var (bone, value, rest, basePose) in edits)
        {
            var track = FindBoneKeyDestination(selectedActor.Binding, bone, rest.HasValue, time);
            var previousBone = track?.Bone;
            if (track == null)
            {
                track = new() { Bone = bone };
                ActorAnimationTimeline.BoneTracks.Add(track);
            }
            int index = track.FindNearestKey(time);
            var existing = index >= 0 ? track.Keyframes[index] : null;
            var keyedBase = basePose.ForChannels(value);
            ActorBoneKeyframe key;
            if (existing != null)
            {
                var targetRest = rest ?? ReadSelectedActorBoneRest(bone);
                var valueInCurrentRig = existing.ValueFor(targetRest);
                var baseInCurrentRig = existing.BasePoseFor(targetRest);
                var mergedValue = MergeBoneChannels(valueInCurrentRig, value);
                var mergedBase = MergeBoneChannels(baseInCurrentRig, keyedBase);
                if (bodyPoseSnapshot) mergedBase = basePose.Without(mergedValue).Overlay(mergedBase.ForChannels(mergedValue));
                key = existing with { Time = synchronizeTime ? time : existing.Time,
                    Value = mergedValue, SourceRest = rest, BasePose = mergedBase, Interpolation = interpolation,
                    IsBodyPoseSnapshot = existing.IsBodyPoseSnapshot || bodyPoseSnapshot };
                track.Keyframes[index] = key;
            }
            else
            {
                key = new(time, value, interpolation) { SourceRest = rest, BasePose = bodyPoseSnapshot ? basePose : keyedBase,
                    IsBodyPoseSnapshot = bodyPoseSnapshot };
                track.Keyframes.Add(key);
            }
            if (index < 0 || synchronizeTime) track.Keyframes.Sort(static (left, right) => left.Time.CompareTo(right.Time));
            track.InvalidateSampleIndex();
            changes?.Add(new(ActorAnimationTimeline.BoneTracks.IndexOf(track), previousBone, existing, track.Bone, key));
        }
        // A key inserted away from the cursor cannot take over the current pose.
        // A nearby existing cut may be reused but only becomes visible at its stored time.
        bool transfersDraft = changes != null && ReferenceEquals(sample.Timeline, ActorAnimationTimeline) &&
            changes.TrueForAll(change => change.After?.Time == sample.Time);
        var previousDraft = transfersDraft ? SelectedBoneDraft?.Clone() : null;
        CaptureCurrentAnimationToSelectedWorkspaceEntry();
        // A registered multi-actor track can be a separate source. Committing an editor key
        // transfers ownership only when that key can actually drive the displayed bone.
        if (transfersDraft && SelectedBoneDraft is { } draft && SelectedActorWorkspaceEntry is { } actor)
        {
            Dictionary<ActorBoneId, ActorBoneAdjustment>? takeChannels = null;
            if (draft.Values.Count > 0 && !nativeBoneRecording && ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Rendered) &&
                ActorAnimationTimeline.BoneTracks.Any(track => track.RenderedCapture))
            {
                takeChannels = new();
                AppendActorBonePreview(actor, new(), takeChannels: takeChannels);
            }
            foreach (var edit in edits)
            {
                if (!ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.For(edit.Bone))) continue;
                // Only a channel both written and visible on the editable track can take over its draft.
                if (draft.Values.TryGetValue(edit.Bone, out var manual))
                {
                    var handedOff = edit.Value.Without(takeChannels?.GetValueOrDefault(edit.Bone) ?? default);
                    var retained = manual.Value.Without(handedOff);
                    if (!retained.IsEmpty)
                    {
                        draft.SetValue(edit.Bone, retained, manual.Rig, merge: false, manual.BasePose, manual.Authored.ForChannels(retained));
                        continue;
                    }
                }
                draft.Remove(edit.Bone);
            }
            if (commitFace && ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Face)) draft.Face = null;
            if (!draft.HasContent) boneDrafts.Remove(actor.Id);
        }
        if (changes != null)
            PushEditorUndoSnapshot(new BoneKeyHistory(selectedActor.Id, changes, CaptureBakedDraft(selectedActor, previousDraft, SelectedBoneDraft), []), true);
        previewBoneTracks = true;
        PublishBonePreview();
        return true;
    }

    internal void DeleteSelectedActorBoneKey(ActorBoneId bone, float time)
    {
        if (IsActorWorkspaceRecording || IsActorAnimationRecording || SelectedActorWorkspaceEntry is not { } actor) return;
        var track = ActorAnimationTimeline.BoneTracks.FirstOrDefault(item => !item.RenderedCapture && item.Bone == bone);
        if (track?.Keyframes.Find(key => key.Time == time) is not { } key) return;
        int trackIndex = ActorAnimationTimeline.BoneTracks.IndexOf(track);
        string token = GroupMemberToken(TimelineKeyId("bones", key.Id));
        var groups = timelineKeyGroups.Select((group, index) => (group, index)).Where(g => g.group.Members.Contains(token))
            .Select(g => (Before: g.group.Clone(), g.index)).ToArray();
        ForgetGroupMember("bones", key.Id);
        track.Keyframes.Remove(key);
        track.InvalidateSampleIndex();
        if (track.Keyframes.Count == 0) ActorAnimationTimeline.BoneTracks.Remove(track);
        CaptureCurrentAnimationToSelectedWorkspaceEntry();
        var groupChanges = groups.Select(g => new BoneKeyGroupChange(g.index, g.Before,
            timelineKeyGroups.Find(item => item.Id == g.Before.Id)?.Clone())).ToArray();
        PushEditorUndoSnapshot(new BoneKeyHistory(actor.Id, [new(trackIndex, bone, key, track.Keyframes.Count != 0 ? bone : null, null)],
            null, groupChanges), true);
        PublishBonePreview();
    }

    internal bool AddBoneKeyFromDraft(bool? retarget = null, KeyframeInterpolationMode interpolation = KeyframeInterpolationMode.Smooth)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || SelectedBoneDraft is not { } draft) return false;
        var edits = CurrentManualEdits(actor.Binding, draft.ValuesFor(draft.Focus)).ToDictionary();
        return AddActorBoneKeyGroup(edits.ToDictionary(edit => edit.Key, edit => edit.Value.Value),
            interpolation, retarget ?? RetargetNewBoneKeys, bakedBases: edits.ToDictionary(edit => edit.Key, edit => edit.Value.BasePose));
    }

    private static bool IsSelectedBoneKey(HashSet<string> tokens, ActorBoneKeyframe key) => tokens.Contains(TimelineKeyId("bones", key.Id));

    private static void RemoveActorBoneKeys(ActorAnimationTimeline timeline, HashSet<string> tokens)
    {
        foreach (var track in timeline.BoneTracks)
        {
            int previousCount = track.Keyframes.Count;
            track.Keyframes.RemoveAll(key => IsSelectedBoneKey(tokens, key));
            if (track.Keyframes.Count != previousCount) track.InvalidateSampleIndex();
        }
        timeline.BoneTracks.RemoveAll(track => track.Keyframes.Count == 0);
        var activeTakeIds = timeline.BoneTracks.Where(static track => track.RenderedCapture && !string.IsNullOrEmpty(track.RenderedTakeId))
            .Select(static track => track.RenderedTakeId).ToHashSet(StringComparer.Ordinal);
        timeline.RenderedBoneTakes.RemoveAll(take => !activeTakeIds.Contains(take.Id));
    }

    private static bool CanMoveBoneKeys(ActorAnimationTimeline timeline, HashSet<string> tokens, float delta)
    {
        foreach (var track in timeline.BoneTracks)
        {
            if (!track.Keyframes.Exists(key => IsSelectedBoneKey(tokens, key))) continue;
            var times = track.Keyframes.Select(key => IsSelectedBoneKey(tokens, key) ? Math.Max(0, key.Time + delta) : key.Time)
                .Order().ToArray();
            for (int i = 0; i < times.Length; i++)
                if (!float.IsFinite(times[i]) || (i > 0 && times[i] - times[i - 1] < .0005f))
                    return false;
        }
        return TryRetimeRenderedTakes(timeline, tokens, time => Math.Max(0, time + delta), out _);
    }

    private readonly record struct RenderedSpan(ActorBoneId Bone, ActorBoneTakeRange Range, bool Changed);

    private static bool HasRenderedTakeConflict(IEnumerable<RenderedSpan> spans) => FindRenderedTakeConflict(spans).HasValue;

    private static (RenderedSpan First, RenderedSpan Second)? FindRenderedTakeConflict(IEnumerable<RenderedSpan> spans)
    {
        foreach (var bone in spans.GroupBy(span => span.Bone))
        {
            RenderedSpan? furthest = null, furthestEdited = null;
            foreach (var span in bone.OrderBy(item => item.Range.StartTime))
            {
                if ((span.Changed ? furthest : furthestEdited) is { } prior && span.Range.StartTime <= prior.Range.EndTime)
                    return (prior, span);
                if (!furthest.HasValue || span.Range.EndTime > furthest.Value.Range.EndTime) furthest = span;
                if (span.Changed && (!furthestEdited.HasValue || span.Range.EndTime > furthestEdited.Value.Range.EndTime))
                    furthestEdited = span;
            }
        }
        return null;
    }

    private static bool TryRetimeRenderedTakes(ActorAnimationTimeline timeline, HashSet<string> tokens,
        Func<float, float> mapTime, out Dictionary<string, ActorBoneTakeRange> updates) =>
        TryRetimeRenderedTakes(timeline, tokens, key => mapTime(key.Time),
            (range, end) => mapTime(end ? range.EndTime : range.StartTime), out updates);

    private static bool TryRetimeRenderedTakes(ActorAnimationTimeline timeline, HashSet<string> tokens,
        Func<ActorBoneKeyframe, float> moveKey, Func<ActorBoneTakeRange, bool, float> moveBoundary,
        out Dictionary<string, ActorBoneTakeRange> updates, IReadOnlyDictionary<string, ActorBoneTakeRange>? restoredBounds = null)
    {
        updates = new(StringComparer.Ordinal);
        if (!tokens.Any(token => token.StartsWith("bones:", StringComparison.Ordinal))) return true;
        var saved = timeline.RenderedBoneTakes.ToDictionary(range => range.Id, StringComparer.Ordinal);
        var spans = new List<RenderedSpan>();
        var takes = timeline.BoneTracks.Where(track => track.RenderedCapture && track.Keyframes.Count > 0)
            .GroupBy(track => (track.RenderedTakeId, Legacy: string.IsNullOrEmpty(track.RenderedTakeId) ? (ActorBoneId?)track.Bone : null));
        foreach (var take in takes)
        {
            bool whole = true, edited = false;
            float first = float.PositiveInfinity, last = float.NegativeInfinity;
            float editedStart = float.PositiveInfinity, editedEnd = float.NegativeInfinity;
            float keptStart = float.PositiveInfinity, keptEnd = float.NegativeInfinity;
            foreach (var track in take)
                foreach (var key in track.Keyframes)
                {
                    first = Math.Min(first, key.Time);
                    last = Math.Max(last, key.Time);
                    if (!IsSelectedBoneKey(tokens, key))
                    {
                        whole = false;
                        keptStart = Math.Min(keptStart, key.Time);
                        keptEnd = Math.Max(keptEnd, key.Time);
                        continue;
                    }
                    float time = moveKey(key);
                    edited = true;
                    editedStart = Math.Min(editedStart, time);
                    editedEnd = Math.Max(editedEnd, time);
                }

            var range = saved.GetValueOrDefault(take.Key.RenderedTakeId) ?? new(take.Key.RenderedTakeId, first, last);
            if (edited)
            {
                float start, end;
                if (restoredBounds != null)
                {
                    float firstKey = Math.Min(keptStart, editedStart), lastKey = Math.Max(keptEnd, editedEnd);
                    start = firstKey;
                    end = lastKey;
                    if (saved.ContainsKey(range.Id))
                    {
                        if (!restoredBounds.TryGetValue(range.Id, out var target)) return false;
                        start = target.StartTime;
                        end = target.EndTime;
                        if (start > firstKey || end < lastKey) return false;
                    }
                }
                else
                {
                    start = !whole ? range.StartTime : range.Id.Length == 0 ? editedStart : moveBoundary(range, false);
                    end = !whole ? range.EndTime : range.Id.Length == 0 ? editedEnd : moveBoundary(range, true);
                    start = Math.Min(start, editedStart);
                    end = Math.Max(end, editedEnd);
                }
                if (!float.IsFinite(start) || !float.IsFinite(end) || start < 0 || start > end) return false;
                range = range with { StartTime = start, EndTime = end };
                if (range.Id.Length != 0) updates[range.Id] = range;
            }
            foreach (var track in take) spans.Add(new(track.Bone, range, edited));
        }
        return !HasRenderedTakeConflict(spans);
    }

    private static void ApplyRenderedTakeRanges(ActorAnimationTimeline timeline, Dictionary<string, ActorBoneTakeRange> updates)
    {
        for (int i = 0; i < timeline.RenderedBoneTakes.Count; i++)
            if (updates.TryGetValue(timeline.RenderedBoneTakes[i].Id, out var range))
                timeline.RenderedBoneTakes[i] = range;
    }

    private bool CanMoveActorBoneKeys(HashSet<string> tokens, float delta)
    {
        if (!tokens.Any(token => token.StartsWith("bones:", StringComparison.Ordinal) || token.Contains(":bones:", StringComparison.Ordinal)))
            return true;
        if (ActorWorkspaceEntries.Count == 0) return CanMoveBoneKeys(ActorAnimationTimeline, tokens, delta);
        return ActorWorkspaceEntries.All(actor => CanMoveBoneKeys(
            actor.Id == SelectedActorWorkspaceEntry?.Id ? ActorAnimationTimeline : actor.AnimationTimeline,
            TimelineKeyReference.ForActor(tokens, actor.Id, actor.Id == SelectedActorWorkspaceEntry?.Id), delta));
    }

    private static void MoveBoneKeys(ActorAnimationTimeline timeline, HashSet<string> tokens, float delta)
    {
        if (!TryRetimeRenderedTakes(timeline, tokens, time => Math.Max(0, time + delta), out var updates)) return;
        ApplyRenderedTakeRanges(timeline, updates);
        foreach (var track in timeline.BoneTracks)
        {
            bool changed = false;
            for (int i = 0; i < track.Keyframes.Count; i++)
            {
                var key = track.Keyframes[i];
                if (IsSelectedBoneKey(tokens, key))
                {
                    track.Keyframes[i] = key with { Time = Math.Max(0, key.Time + delta) };
                    changed = true;
                }
            }
            if (changed)
            {
                track.Keyframes.Sort(static (left, right) => left.Time.CompareTo(right.Time));
                track.InvalidateSampleIndex();
            }
        }
    }

    private static bool TryNormalizeBoneAdjustment(ActorBoneAdjustment value, out ActorBoneAdjustment normalized)
    {
        try { normalized = value.Normalize(); return true; }
        catch (InvalidDataException) { normalized = default; return false; }
    }

    private void PublishBonePreview()
    {
        if (boneDriver == null) return;
        ObserveBoneScene();
        bool mirrorFacesOnly = !boneDriver.IsGPose && !boneDriver.AllowWorldPreview;
        boneDriver.AllowWorldMirrorFacePreview = mirrorFacesOnly && receivedMirrorPoses.Values.Any(pose =>
            pose.Binding.LocalEntityGeneration == 0 && pose.FaceControls.Count != 0);
        if (mirrorFacesOnly)
        {
            var pose = new List<ActorBonePreview>();
            if (AppendWorldMirrorPose(pose)) boneDriver.PublishWorldRemotePose(pose.ToArray());
            else boneDriver.Publish(pose.ToArray());
            return;
        }
        if (!previewBoneTracks && boneDrafts.Count == 0 && !IsActorWorkspacePlaying && !IsActorAnimationPlaying &&
            !IsMultiActorAnimationPlaying && !((IsActorPlaying || pausedPlayback?.Actor == true) && DrivesRootAnimation) && groupActorPlaybacks.Count == 0 &&
            pausedPlayback is not { Workspace: true } and not { Animation: true } and not { Multi: true } &&
            receivedMirrorPoses.Count == 0 && !ActorWorkspaceEntries.Any(actor => actor.BoneKeyPreviewTime.HasValue))
        {
            boneDriver.Publish([]);
            return;
        }

        var preview = new List<ActorBonePreview>();
        var pins = boneDrafts.Count == 0 ? null : new List<BodyIkPreview>();
        List<MutedBoneLayers>? muted = null;
        foreach (var actor in ActorWorkspaceEntries)
        {
            var actorMutes = actor.DisabledTracks.Count == 0 ? null : (muted ??= new());
            if (receivedMirrorPoses.TryGetValue(actor, out var mirror))
                AppendReceivedMirrorPose(actor, mirror, preview, pins, actorMutes);
            else if (!IsMirrorActorPinned(actor)) AppendActorBonePreview(actor, preview, pins: pins, muted: actorMutes);
        }
        if (poseRecording is { } recording && boneDriver.ReportsEvaluatedPoseSamples &&
            SelectedActorWorkspaceEntry is { } owner && owner.Id == recording.Role)
        {
            recording.AwaitsRender = preview.Any(item => item.Actor.ObjectIndex == owner.Binding.ObjectIndex &&
                ActorBoneLanes.For(item.Bone) == ActorBoneLanes.Body) || pins?.Any(pin => pin.Actor.ObjectIndex == owner.Binding.ObjectIndex) == true;
            if (recording.AwaitsRender)
            {
                var sample = ActorAnimationPlaybackSample(owner);
                var request = RequestPoseRecordSample(recording, owner, SolvedPoseRecordTime(sample.Time, sample.Playing));
                boneDriver.PublishPoseFrame(preview.ToArray(), pins?.ToArray() ?? [], muted?.ToArray() ?? [], owner.Binding, request.Time, request.Revision);
                return;
            }
        }
        boneDriver.PublishPoseFrame(preview.ToArray(), pins?.ToArray() ?? [], muted?.ToArray() ?? []);
    }

    private void HandPoseToPlayback(TimelineActorEntity actor, ActorAnimationTimeline timeline)
    {
        if (poseRecording == null)
        {
            EndPoseEdit(actor);
            return;
        }
        if (IsRecordingPoseOf(actor)) return;
        // The other actor may be contributing a static body against a keyed face or vice versa.
        string? keyedLane = null;
        foreach (var track in timeline.BoneTracks)
        {
            if (track.RenderedCapture || track.Keyframes.Count == 0) continue;
            string lane = ActorBoneLanes.For(track);
            if (!ActorBoneLanes.Enabled(actor.DisabledTracks, lane)) continue;
            if (keyedLane != null && keyedLane != lane)
            {
                EndPoseEdit(actor);
                return;
            }
            keyedLane = lane;
        }
        if (keyedLane != null) EndPoseEdit(actor, keyedLane);
    }

    private void PrepareBoneDraftsForSeek(float rootTime, float animationTime, TimelineActorEntity? keepDraftOf)
    {
        if (IsActorPoseRecording) CaptureActorPoseRecord(boundary: true);
        var previousPassiveTime = poseTimeBeforePassiveCursor;
        poseTimeBeforePassiveCursor = null;
        var paused = pausedPlayback;
        bool scopedActors = paused is not { Director: true } &&
            paused is { Workspace: true } or { Animation: true } or { Multi: true } or { Actor: true };
        foreach (var actor in ActorWorkspaceEntries)
        {
            // Independently running groups keep their local time when the director cursor moves.
            if (groupActorPlaybacks.ContainsKey(actor.Id)) continue;
            var sample = ActorAnimationPlaybackSample(actor);
            float previous = sample.Time;
            float target = animationTime;
            if (scopedActors)
            {
                if (!sample.Playing) continue;
                if (paused!.Workspace) target = ActorAnimationTime(actor, animationTime);
                else if (paused.Actor && DrivesRootAnimation && RootPlaybackOwns(actor)) target = rootTime;
            }
            else
            {
                if (actor.BoneKeyPreviewTime == null && previousPassiveTime is { } localTime)
                {
                    previous = localTime;
                    if (!scrubbingBoneTracks || paused?.Director == true) previous = ActorAnimationTime(actor, previous);
                }
                if (paused?.Director == true) target = ActorAnimationTime(actor, animationTime);
            }
            actor.BoneKeyPreviewTime = null;
            actor.RootKeyPreviewTime = null;
            completedRenderedTakeActorIds.Remove(actor.Id);
            // Two distinct sample times can straddle a Cut even within the key insertion tolerance.
            if (previous != target && actor != keepDraftOf) HandPoseToPlayback(actor, sample.Timeline);
        }
    }

    private (ActorAnimationTimeline Timeline, float Time, bool Playing) ActorAnimationPlaybackSample(TimelineActorEntity actor)
    {
        var timeline = actor.Id == SelectedActorWorkspaceEntry?.Id ? ActorAnimationTimeline : actor.AnimationTimeline;
        var paused = pausedPlayback;
        if (groupActorPlaybacks.TryGetValue(actor.Id, out var group))
            return (timeline, actor.BoneKeyPreviewTime ?? GroupAnimationTime(group), true);
        if (IsActorWorkspacePlaying || paused?.Workspace == true)
        {
            if (actorWorkspacePlaybackEntityIds == null || actorWorkspacePlaybackEntityIds.Contains(actor.Id))
                return (timeline, ActorAnimationTime(actor, actorWorkspaceAnimationPlaybackTime), true);
        }
        else if (IsActorAnimationPlaying || paused?.Animation == true)
        {
            if (singleAnimationBinding != null && SameSceneBinding(singleAnimationBinding, actor.Binding) &&
                (singleAnimationActorId == null || singleAnimationActorId == actor.Id))
                return (timeline, actorAnimationPlaybackTime, true);
        }
        else if (IsMultiActorAnimationPlaying || paused?.Multi == true)
        {
            var track = ActorAnimationTracks.FirstOrDefault(track => SameActorBinding(track.Binding, actor.Binding));
            if (track != null) return (track.Timeline, multiActorAnimationPlaybackTime, true);
        }
        if ((IsActorPlaying || paused?.Actor == true) && DrivesRootAnimation && RootPlaybackOwns(actor))
            return (timeline, actorPlaybackTime, true);
        if (actor.BoneKeyPreviewTime is { } selectedTime) return (timeline, selectedTime, false);
        return (timeline, scrubbingBoneTracks && paused?.Director != true ? directorActorAnimationPlaybackTime :
            ActorAnimationTime(actor, directorActorAnimationPlaybackTime), false);
    }

    // The render queue, solver seed and baked keys must agree about the role's playhead.
    private void AppendActorBonePreview(TimelineActorEntity actor, List<ActorBonePreview> preview,
        bool ikInput = false, bool includeSolution = true, Dictionary<ActorBoneId, ActorBoneAdjustment>? takeChannels = null,
        List<BodyIkPreview>? pins = null, List<MutedBoneLayers>? muted = null, FaceDraft? faceOverride = null)
    {
        if (boneDriver == null || actor.Binding.ObjectIndex == ushort.MaxValue || appearanceDriver?.IsRedrawing(actor.Binding) == true) return;
        var (timeline, time, playing) = ActorAnimationPlaybackSample(actor);
        if (!playing && !previewBoneTracks && actor.BoneKeyPreviewTime == null && !boneDrafts.ContainsKey(actor.Id) &&
            faceOverride == null) return;
        if (muted != null)
        {
            bool bodyMuted = !ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Body);
            bool faceMuted = !ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Face);
            if (bodyMuted || faceMuted) muted.Add(new(actor.Binding, bodyMuted, faceMuted));
        }
        if (actor.DisabledTracks.Contains(ActorBoneLanes.All)) return;
        var tracks = timeline.BoneTracks;
        var takeRanges = timeline.RenderedBoneTakes;
        var draft = boneDrafts.GetValueOrDefault(actor.Id);
        var actorPreview = new Dictionary<ActorBoneId,
            (ActorBoneAdjustment Value, ActorBoneRigIdentity? Rig, ActorBoneAdjustment BasePose)>();
        var renderedPreview = new Dictionary<ActorBoneId, (ActorBoneAdjustment Value, ActorBoneRigIdentity? Rig)>();
        var renderedLayer = renderedPreview;
        var draftChannels = new Dictionary<ActorBoneId, ActorBoneAdjustment>();
        foreach (var track in tracks.Where(static track => !track.RenderedCapture))
        {
            if (!ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.For(track)) ||
                ikInput && ActorBoneLanes.For(track.Bone) != ActorBoneLanes.Body) continue;
            var target = ResolvePlaybackBone(actor.Binding, track, out var rest);
            var previous = actorPreview.GetValueOrDefault(target);
            var sample = SampleOrdinaryTrack(track, time, target, rest, previous.Value, previous.BasePose);
            if (!sample.Value.IsEmpty) actorPreview[target] = (sample.Value, null, sample.BasePose);
        }
        var face = !ikInput && ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Face)
            ? faceOverride ?? CurrentFaceDraft(actor, draft) : null;
        var body = includeSolution && ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Body)
            ? CurrentBodyDraft(actor, draft, out _) : null;
        if (pins != null && body is { Targets.Count: > 0 })
            pins.Add(new(actor.Binding, body.Rig, body.Targets, body.ConstraintMode, BodyIkFollowThreshold));
        if (face != null)
            foreach (var (bone, value) in face.Pose)
                MergeDraft(bone, value, face.Rig, face.BasePose(bone));
        if (draft != null)
        {
            foreach (var (bone, edit) in CurrentManualEdits(actor.Binding, draft.Values))
                if (ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.For(bone)) &&
                    (!ikInput || ActorBoneLanes.For(bone) == ActorBoneLanes.Body))
                    MergeDraft(bone, edit.Value, edit.Rig, edit.BasePose);
            if (body != null)
                foreach (var (bone, value) in body.Solution)
                {
                    var joint = body.Rig.Joints.FirstOrDefault(candidate => candidate.Bone == bone);
                    var basePose = joint.Bone == bone
                        ? new ActorBoneAdjustment(joint.Position, joint.Rotation, joint.Scale) : default;
                    MergeDraft(bone, value, body.NativeIdentity, basePose);
                }
        }
        // Suppress the old Take for sampling without changing its authored switch.
        bool capturesThisActor = nativeBoneRecording && (actor.Id == nativeBoneRecordActorId ||
            nativeBoneRecordBinding != null && SameSceneBinding(actor.Binding, nativeBoneRecordBinding));
        if (!capturesThisActor && ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Rendered))
        {
            // Unranged archives hold their last sample. An active Take owns the channels it has keyed.
            foreach (var track in tracks)
                if (track.RenderedCapture && string.IsNullOrEmpty(track.RenderedTakeId)) SampleRendered(track);
            // A group has its own Take clock. Its stop hands the actor back to the
            // director, including a Take already released at the director's end.
            if (takeRanges.Count != 0 && (!completedRenderedTakeActorIds.Contains(actor.Id) || groupActorPlaybacks.ContainsKey(actor.Id)))
            {
                // A ranged Take takes over keyed channels from unranged archives. Within either layer
                // an exact partial takes precedence over a portable match, independent of storage order.
                if (renderedPreview.Count != 0) renderedLayer = new();
                foreach (var track in tracks)
                {
                    if (!track.RenderedCapture || string.IsNullOrEmpty(track.RenderedTakeId)) continue;
                    var take = takeRanges.FirstOrDefault(range => range.Id == track.RenderedTakeId);
                    if (take != null && time >= take.StartTime && time <= take.EndTime) SampleRendered(track);
                }
                if (renderedLayer != renderedPreview)
                    foreach (var (bone, edit) in renderedLayer)
                        renderedPreview[bone] = (renderedPreview.GetValueOrDefault(bone).Value.Overlay(edit.Value), edit.Rig);
            }
        }
        foreach (var (bone, edit) in actorPreview)
        {
            renderedPreview.Remove(bone, out var rendered);
            var normal = edit.Value.Without(rendered.Value);
            var item = new ActorBonePreview(actor.Binding, bone, normal.Overlay(rendered.Value), edit.Rig ?? rendered.Rig,
                edit.BasePose.ForChannels(normal), AdditiveBonePose && !normal.IsEmpty, rendered.Value);
            preview.Add(ikInput ? boneDriver.MatchPreviewForEditing(item) : item);
        }
        foreach (var (bone, edit) in renderedPreview)
            preview.Add(new(actor.Binding, bone, edit.Value, edit.Rig, RenderedChannels: edit.Value));

        void SampleRendered(ActorBoneTrack track)
        {
            if (ikInput && ActorBoneLanes.For(track.Bone) != ActorBoneLanes.Body) return;
            var target = ResolvePlaybackBone(actor.Binding, track, out var rest);
            var sample = track.PlaybackKeys(target, rest)?.Sample(time, rest) ?? default;
            if (sample.IsEmpty) return;
            if (takeChannels != null) takeChannels[target] = takeChannels.GetValueOrDefault(target).Overlay(sample);
            var previous = renderedLayer.GetValueOrDefault(target);
            var value = sample.Without(draftChannels.GetValueOrDefault(target));
            if (target != track.Bone) value = value.Without(previous.Value);
            if (value.IsEmpty) return;
            ActorBoneRigIdentity? rig = boneDriver.TryReadBoneRigIdentity(actor.Binding, target.Partial, out var identity)
                ? identity : null;
            renderedLayer[target] = (previous.Value.Overlay(value), rig);
        }

        void MergeDraft(ActorBoneId bone, ActorBoneAdjustment value, ActorBoneRigIdentity rig,
            ActorBoneAdjustment basePose)
        {
            draftChannels[bone] = draftChannels.GetValueOrDefault(bone).Overlay(value);
            basePose = basePose.ForChannels(value);
            var existing = actorPreview.GetValueOrDefault(bone);
            if (existing.Rig == null || existing.Rig == rig || rig == default)
            {
                value = MergeBoneChannels(existing.Value, value);
                basePose = MergeBoneChannels(existing.BasePose, basePose);
            }
            actorPreview[bone] = (value, rig == default ? existing.Rig : rig, basePose);
        }
    }

    private void ReleaseBonePreview()
    {
        if (preserveBoneDraftsDuringCleanup) return;
        EndAllPoseEdits();
        previewBoneTracks = scrubbingBoneTracks = false;
        boneDriver?.Publish([]);
    }
}
