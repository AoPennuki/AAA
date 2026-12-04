using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

// Parameter-track clipboard adapted from the existing AAA2 reconstruction.
public sealed partial class TimelineController
{
    private sealed record ClipboardKey(string? ActorId, ActorBinding? Binding, string Track, float DirectorTime, object Data, string? SceneObjectId = null, float SourceRate = 1, string SourceToken = "", string? ScenePartId = null);
    private sealed record BoneClipboardKey(ActorBoneId Bone, ActorBoneKeyframe Key, bool RenderedCapture,
        string RenderedTakeId, ActorBoneTakeRange? TakeRange, bool IsFragment = false, float? TimeBeforeSnap = null);
    private static (string?, string, ActorBoneId?) SourceTake(string? actorId, BoneClipboardKey bone) =>
        (actorId, bone.RenderedTakeId, string.IsNullOrEmpty(bone.RenderedTakeId) ? bone.Bone : null);
    private sealed record PeerAnimationPasteHistory(Dictionary<string, ActorAnimationTimeline> Timelines) : EditorUndoSnapshot;

    private bool CanEditPeerAnimationDuringCapture(TimelineActorEntity actor) =>
        !RecordsActorRoot(actor) && actor.Id != nativeBoneRecordActorId && actor.Id != poseRecording?.Role;

    private PeerAnimationPasteHistory CapturePeerAnimationPaste(IEnumerable<string> roles) => new(
        ActorWorkspaceEntries.Where(actor => roles.Contains(actor.Id))
            .ToDictionary(actor => actor.Id, actor => CloneActorAnimationTimeline(actor.AnimationTimeline), StringComparer.Ordinal));

    private bool SwapPeerAnimationPaste(PeerAnimationPasteHistory saved, out PeerAnimationPasteHistory counterpart)
    {
        counterpart = saved;
        var actors = ActorWorkspaceEntries.Where(actor => saved.Timelines.ContainsKey(actor.Id)).ToArray();
        if (actors.Length != saved.Timelines.Count || actors.Any(actor => !CanEditPeerAnimationDuringCapture(actor)))
            return false;
        CaptureCurrentEditorsToSelectedWorkspaceEntry();
        counterpart = CapturePeerAnimationPaste(saved.Timelines.Keys);
        foreach (var actor in actors)
            actor.AnimationTimeline = CloneActorAnimationTimeline(saved.Timelines[actor.Id]);
        RefreshCurrentEditorsFromSelectedWorkspace();
        AfterTimelineBulkEdit(membershipChanged: false);
        return true;
    }

    private readonly List<ClipboardKey> timelineKeyClipboard = new();
    public bool HasTimelineKeyClipboard => timelineKeyClipboard.Count != 0;
    public string TimelineKeyClipboardStatus { get; private set; } = string.Empty;

    public bool CopyTimelineKeyframes(IEnumerable<string> keyIds)
    {
        var selected = keyIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
        if (selected.Count == 0) { TimelineKeyClipboardStatus = "没有选中的关键帧。"; return false; }
        var copied = new List<ClipboardKey>();
        void Camera(string track, string id, float time, object frame)
        {
            if (!IsPlaybackHold(id) && selected.Contains(TimelineKeyId(track, id)))
                copied.Add(new(null, null, track, ToDirectorCameraTime(time), CloneClipboardFrame(track, frame, time, false), SourceRate: CameraPlaybackScale, SourceToken: TimelineKeyId(track, id)));
        }
        foreach (var entry in sceneObjects)
        {
            foreach (var frame in entry.Keys)
                if (selected.Contains(SceneKeyToken(entry.Id, "scene-transform", frame.Id)))
                    copied.Add(new(null, null, "scene-transform", frame.Time, frame.Clone(), entry.Id, SourceToken: SceneKeyToken(entry.Id, "scene-transform", frame.Id)));
            foreach (var cue in entry.Cues)
                if (selected.Contains(SceneKeyToken(entry.Id, "scene-cue", cue.Id)))
                    copied.Add(new(null, null, "scene-cue", cue.Time, cue.Clone(), entry.Id, SourceToken: SceneKeyToken(entry.Id, "scene-cue", cue.Id)));
            if (entry.PartTracks is { } parts)
                foreach (var (part, keys) in parts)
                    foreach (var key in keys)
                    {
                        string token = SceneKeyToken(entry.Id, ScenePartLane, key.Id);
                        if (selected.Contains(token))
                            copied.Add(new(null, null, ScenePartLane, key.Time, key.Clone(), entry.Id, SourceToken: token, ScenePartId: part));
                    }
        }
        foreach(var key in WorldTimeline.Keyframes)if(selected.Contains(TimelineKeyId("world",key.Id)))copied.Add(new(null,null,"world",key.Time,WorldTimeline.CloneKey(key), SourceToken: TimelineKeyId("world", key.Id)));
        foreach (var key in CameraTimeline.Keyframes) Camera("camera", key.Id, key.Time, key);
        foreach (var key in CameraTimeline.LensKeyframes) Camera("lens", key.Id, key.Time, key);
        foreach (var key in CameraTimeline.FovKeyframes) Camera("fov", key.Id, key.Time, key);
        foreach (var key in CameraTimeline.DistanceKeyframes) Camera("distance", key.Id, key.Time, key);
        foreach (var key in CameraTimeline.DofKeyframes) Camera("dof", key.Id, key.Time, key);
        void Actor(string? actorId, ActorBinding? binding, ActorTimeline root, ActorAnimationTimeline animation)
        {
            var tokens = actorId == null ? selected : TimelineKeyReference.ForActor(selected, actorId, actorId == SelectedActorWorkspaceEntry?.Id);
            void Add(string track, string id, float time, object frame, bool rootTrack = false)
            {
                if (tokens.Contains(TimelineKeyId(track, id))) copied.Add(new(actorId, binding == null ? null : CloneBinding(binding), track,
                    rootTrack ? ToDirectorActorRootTime(time) : ToDirectorActorAnimationTime(time), CloneClipboardFrame(track, frame, time, false),
                    SourceRate: rootTrack ? ActorRootPlaybackScale : ActorAnimationPlaybackScale, SourceToken: actorId == null ? TimelineKeyId(track, id) : TimelineKeyReference.Actor(actorId, track, id)));
            }
            foreach (var key in root.Keyframes)
                if (!IsPlaybackHold(key.Id)) Add("root", key.Id, key.Time, key, true);
            foreach (var key in animation.Keyframes) Add("anim", key.Id, key.Time, key);
            foreach (var key in animation.ParameterKeyframes) Add("params", key.Id, key.Time, key);
            foreach(var key in animation.RaceKeyframes) Add("race",key.Id,key.Time,key);
            var boneIds = tokens.Where(token => token.StartsWith("bones:", StringComparison.Ordinal))
                .Select(token => token["bones:".Length..]).ToHashSet(StringComparer.Ordinal);
            if (boneIds.Count != 0)
            {
                var ranges = animation.RenderedBoneTakes.ToDictionary(range => range.Id, StringComparer.Ordinal);
                var complete = WholeSelectedTakeRanges(animation, boneIds).Select(range => range.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var bone in animation.BoneTracks)
                    foreach (var key in bone.Keyframes)
                        if (boneIds.Contains(key.Id)) Add("bones", key.Id, key.Time, new BoneClipboardKey(bone.Bone, key,
                            bone.RenderedCapture, bone.RenderedTakeId, ranges.GetValueOrDefault(bone.RenderedTakeId),
                            IsFragment: bone.RenderedCapture && !complete.Contains(bone.RenderedTakeId)));
            }
            foreach (var key in animation.LipKeyframes) Add("lip", key.Id, key.Time, key);
            foreach (var key in animation.GazeKeyframes) Add("gaze", key.Id, key.Time, key);
            foreach (var key in animation.NativeEyeKeyframes) Add("native_eye", key.Id, key.Time, key);
            foreach (var key in animation.VfxEvents) Add("vfx", key.Id, key.Time, key);
        }
        if (ActorWorkspaceEntries.Count == 0) Actor(null, null, ActorTimeline, ActorAnimationTimeline);
        else foreach (var actor in ActorWorkspaceEntries)
        {
            bool editor = actor.Id == SelectedActorWorkspaceEntry?.Id && !IsActorWorkspaceRecording;
            Actor(actor.Id, actor.Binding, editor ? ActorTimeline : actor.RootTimeline, editor ? ActorAnimationTimeline : actor.AnimationTimeline);
        }
        if (copied.Count != selected.Count) { TimelineKeyClipboardStatus = "选区失效或关键帧 ID 重复，未复制。"; return false; }
        copiedGroupTree = null;
        timelineKeyClipboard.Clear();
        clipboardTrackKind = null;
        clipboardRootTrackOffset = null;
        timelineKeyClipboard.AddRange(copied);
        if (timelineKeyClipboard.Count < timelineKeyClipboard.Capacity / 4) timelineKeyClipboard.TrimExcess();
        TimelineKeyClipboardStatus = $"已复制 {copied.Count} 个关键帧。";
        return true;
    }

    private TimelineKeyGroup[]? copiedGroupTree;
    internal bool HasCopiedGroupTree => copiedGroupTree != null;

    internal bool CopyTimelineGroupTree(string groupId, bool includeSiblings = true)
    {
        var group = timelineKeyGroups.Find(item => item.Id == groupId);
        if (group == null) return false;
        var tree = timelineKeyGroups.Where(item => item == group ||
            includeSiblings && group.ParentId != null && item.ParentId == group.ParentId).Select(item => item.Clone()).ToArray();
        if (!CopyTimelineKeyframes(tree.SelectMany(item => item.Members))) return false;
        copiedGroupTree = tree;
        return true;
    }

    internal bool PasteTimelineGroupTree(float time) =>
        copiedGroupTree != null && PasteTimelineKeys(time, null, null, false, null, null, groupTree: copiedGroupTree);

    internal bool AppendTimelineGroupTree(string groupId, bool alignPosition = true, int editFramesPerSecond = 60)
    {
        var group = timelineKeyGroups.Find(item => item.Id == groupId);
        if (group == null || copiedGroupTree == null || editFramesPerSecond is not (30 or 60))
        {
            TimelineKeyClipboardStatus = "目标组或拼贴帧率不可用，未拼贴。";
            return false;
        }
        var members = timelineKeyGroups.Where(item => item == group ||
            group.ParentId != null && item.ParentId == group.ParentId).SelectMany(item => item.Members).ToHashSet(StringComparer.Ordinal);
        var times = CollectTimelineKeyTimes(members);
        if (times.Count != members.Count || times.Count == 0)
        {
            TimelineKeyClipboardStatus = "目标组含失效关键帧，未拼贴。";
            return false;
        }

        // Leave one edit frame between the outgoing and incoming keys on shared lanes.
        float tail = times.Values.Max();
        tail = Math.Max(tail, CompleteTakeTail(members));
        float sourceLead = timelineKeyClipboard.Min(item => item.Data is BoneClipboardKey { TakeRange: { } range, IsFragment: false }
            ? Math.Min(item.DirectorTime, range.StartTime / item.SourceRate) : item.DirectorTime);
        Vector3 offset = Vector3.Zero;
        CameraKeyframe? cameraSeamTail = null;
        if (alignPosition && !TrySeamOffset(out offset, out cameraSeamTail))
        {
            TimelineKeyClipboardStatus = "源与目标没有共同根轨或相机轨，请选择仅按时间拼贴。";
            return false;
        }

        return PasteTimelineKeys(tail + 1f / editFramesPerSecond + timelineKeyClipboard.Min(item => item.DirectorTime) - sourceLead,
            null, null, false, null, null, groupTree: copiedGroupTree, seamOffset: offset, cameraSeamTail: cameraSeamTail);

        bool TrySeamOffset(out Vector3 translation, out CameraKeyframe? cameraTail)
        {
            cameraTail = null;
            var incomingRoots = timelineKeyClipboard.Where(item => item.Data is ActorRootKeyframe)
                .GroupBy(item => item.ActorId).Select(lane => lane.MinBy(item => item.DirectorTime)!)
                .OrderBy(item => item.DirectorTime).ToArray();
            foreach (var firstRoot in incomingRoots)
            {
                var owner = ActorWorkspaceEntries.FirstOrDefault(actor => actor.Id == firstRoot.ActorId);
                if (firstRoot.ActorId != null && owner == null) continue;
                var root = owner != null ? GroupActorTimelines(owner).Root : ActorTimeline;
                var outgoing = root.Keyframes.Where(key => members.Contains(PoseKeyToken(firstRoot.ActorId, "root", key.Id)))
                    .MaxBy(key => key.Time);
                if (outgoing == null) continue;
                translation = outgoing.Position - ((ActorRootKeyframe)firstRoot.Data).Position;
                return ActorRootKeyframe.IsFinitePosition(translation);
            }

            var incoming = timelineKeyClipboard.Where(item => item.Data is CameraKeyframe).MinBy(item => item.DirectorTime);
            var tailCamera = CameraTimeline.Keyframes.Where(key => members.Contains(TimelineKeyId("camera", key.Id)))
                .MaxBy(key => key.Time);
            translation = Vector3.Zero;
            if (incoming?.Data is not CameraKeyframe firstCamera || tailCamera == null) return false;
            if (incomingRoots.Length == 0)
            {
                cameraTail = tailCamera;
                return true;
            }
            translation = tailCamera.Position - firstCamera.Position;
            return ActorRootKeyframe.IsFinitePosition(translation);
        }
    }

    private float CompleteTakeTail(HashSet<string> members)
    {
        float Tail(ActorAnimationTimeline timeline, HashSet<string> tokens) =>
            WholeSelectedTakeRanges(timeline, LocalKeyIds(tokens, "bones:"))
                .Select(range => ToDirectorActorAnimationTime(range.EndTime)).DefaultIfEmpty().Max();

        if (ActorWorkspaceEntries.Count == 0) return Tail(ActorAnimationTimeline, members);
        return ActorWorkspaceEntries.Max(actor => Tail(GroupActorTimelines(actor).Animation,
            TimelineKeyReference.ForActor(members, actor.Id, false)));
    }

    internal bool ClipboardOnlyBoneKeys => timelineKeyClipboard.Count > 0 && timelineKeyClipboard.All(key => key.Track == "bones");

    public bool PasteTimelineKeyframesAt(float directorTime, string? targetActorId = null, string? replaceTrack = null, bool replaceOverlaps = false, string? targetSceneObjectId = null) =>
        PasteTimelineKeys(directorTime, targetActorId, replaceTrack, replaceOverlaps, targetSceneObjectId, null);

    internal bool PasteTimelineKeysOnBone(float actorTime, string actorId) =>
        PasteTimelineKeys(ToDirectorActorAnimationTime(actorTime), actorId, null, true, null, actorTime);

    internal bool PasteTimelineKeysOnRoot(float actorTime, string? actorId) =>
        PasteTimelineKeys(ToDirectorActorRootTime(actorTime), actorId, null, true, null, null, actorTime);

    internal bool PasteTimelineKeysOnCamera(float cameraTime, string lane) =>
        PasteTimelineKeys(ToDirectorCameraTime(cameraTime), null, null, true, null, null, cameraMarker: (lane, cameraTime));

    private bool PasteTimelineKeys(float directorTime, string? targetActorId, string? replaceTrack, bool replaceOverlaps,
        string? targetSceneObjectId, float? boneAnchor, float? rootAnchor = null, (string Lane, float Time)? cameraMarker = null,
        TimelineKeyGroup[]? groupTree = null, Vector3 seamOffset = default, CameraKeyframe? cameraSeamTail = null)
    {
        if (timelineKeyClipboard.Count == 0 || !float.IsFinite(directorTime) || directorTime < 0)
        { TimelineKeyClipboardStatus = "没有可粘贴的关键帧或时间无效。"; return false; }
        bool bonesOnly = ClipboardOnlyBoneKeys && (replaceTrack == null || ActorBoneLanes.IsLane(replaceTrack));
        bool scopedKeys = replaceTrack == null && timelineKeyClipboard.All(k => k.Track is "root" or "bones" || IsCameraKeyLane(k.Track));
        bool scopedEdit = bonesOnly || scopedKeys;
        bool worldKeyPaste = groupTree == null && replaceTrack == null && timelineKeyClipboard.Any(key => key.Track == "world") &&
            timelineKeyClipboard.All(key => key.Track is "world" or "root" || key.SceneObjectId != null || IsCameraKeyLane(key.Track));
        bool planCamera = scopedKeys || worldKeyPaste;
        if (!scopedEdit && !worldKeyPaste) CaptureCurrentEditorsToSelectedWorkspaceEntry();
        var actorTargets = ActorWorkspaceEntries.ToDictionary(a => a.Id, StringComparer.Ordinal);
        if (targetActorId != null && !actorTargets.ContainsKey(targetActorId))
        { TimelineKeyClipboardStatus = "目标演员不可用，未粘贴。"; return false; }
        if (replaceTrack != null && (clipboardTrackKind != replaceTrack ||
            (timelineKeyClipboard.Any(item => IsActorClipboardTrack(item.Track)) && targetActorId == null)))
        { TimelineKeyClipboardStatus = "剪贴板与目标轨道不匹配，未粘贴。"; return false; }
        if (targetSceneObjectId != null && timelineKeyClipboard.Any(item => item.SceneObjectId == null))
        { TimelineKeyClipboardStatus = "剪贴板包含其他类型的轨道，无法粘贴到世界物体。"; return false; }
        float first = timelineKeyClipboard.Min(item => item.DirectorTime);
        double SourceTime(ClipboardKey item) => item.Data switch
        {
            BoneClipboardKey bone => (double)bone.Key.Time / item.SourceRate,
            ITimedKeyframe key when scopedKeys || worldKeyPaste && (item.Track == "root" || IsCameraKeyLane(item.Track)) => (double)key.Time / item.SourceRate,
            _ => item.DirectorTime,
        };
        double preciseFirst = timelineKeyClipboard.Min(SourceTime);
        // Co-timed lanes can have distinct float representations at their respective playback rates.
        double LaneOrigin(string track) => timelineKeyClipboard.Where(k => k.Track == track && k.DirectorTime == first)
            .Select(SourceTime).DefaultIfEmpty(preciseFirst).Min();
        var origins = planCamera ? timelineKeyClipboard.Select(k => k.Track).Distinct().ToDictionary(lane => lane, LaneOrigin) : null;
        double boneOrigin = origins?.GetValueOrDefault("bones", preciseFirst) ?? preciseFirst;
        double boneStart = boneAnchor ?? (double)(directorTime * ActorAnimationPlaybackScale);
        double rootStart = rootAnchor ?? (double)(directorTime * ActorRootPlaybackScale);
        float MapBoneTime(float original, float rate) =>
            replaceTrack != null ? MapTrackTime(original, rate, ActorAnimationPlaybackScale) :
                (float)(boneStart + ((double)original / rate - boneOrigin) * ActorAnimationPlaybackScale);
        var pastedTakeIds = timelineKeyClipboard
            .Select(static item => (item.ActorId, Bone: item.Data as BoneClipboardKey))
            .Where(static item => item.Bone is { RenderedCapture: true })
            .Select(static item => SourceTake(item.ActorId, item.Bone!))
            .Distinct()
            .ToDictionary(static key => key, static _ => NewKeyframeId());
        var staged = new List<ClipboardKey>();
        var groupRemap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in timelineKeyClipboard)
        {
            float target = directorTime + (item.DirectorTime - first);
            string? sceneId = item.SceneObjectId == null ? null : targetSceneObjectId ?? item.SceneObjectId;
            if (sceneId != null)
            {
                var entry = sceneObjects.Find(x => x.Id == sceneId);
                if (entry == null || (item.Track == "scene-cue" && entry.Kind is not (SceneObjectKind.StaticVfx or SceneObjectKind.ActorVfx)))
                { TimelineKeyClipboardStatus = "目标物体或 VFX 轨道不可用，未粘贴。"; return false; }
                if (item.ScenePartId is { } part && (IsRoomSceneReplica(entry) ||
                    !SceneAssemblyParts(entry).Any(candidate => candidate.Id == part)))
                { TimelineKeyClipboardStatus = "目标物体缺少对应的原版部件，未粘贴。"; return false; }
            }
            float targetRate = item.Track == "root" ? ActorRootPlaybackScale :
                IsActorClipboardTrack(item.Track) ? ActorAnimationPlaybackScale : CameraPlaybackScale;
            float local = item.Track == "world" || sceneId != null ? target : target * targetRate;
            if (item.Data is BoneClipboardKey sourceBone) local = MapBoneTime(sourceBone.Key.Time, item.SourceRate);
            else if (replaceTrack != null)
                local = MapTrackTime(ClipboardOccupiedKey(item).Time, item.SourceRate, targetRate);
            else if ((scopedKeys || worldKeyPaste && (item.Track == "root" || IsCameraKeyLane(item.Track))) && item.Data is ITimedKeyframe)
            {
                bool root = item.Track == "root";
                double start = root ? rootStart : cameraMarker?.Time ?? (double)(directorTime * CameraPlaybackScale);
                local = (float)(start + (SourceTime(item) - origins![item.Track]) * (root ? ActorRootPlaybackScale : CameraPlaybackScale));
            }
            if (!float.IsFinite(local) || local < 0) { TimelineKeyClipboardStatus = "目标时间无效，未粘贴。"; return false; }
            string? actorId = IsActorClipboardTrack(item.Track) ? targetActorId ?? item.ActorId : null;
            if (actorId != null && !actorTargets.ContainsKey(actorId))
            { TimelineKeyClipboardStatus = "原角色已移除，请选择目标角色后粘贴。"; return false; }
            string? pastedId = groupTree != null ? NewKeyframeId() : null;
            object data = CloneClipboardFrame(item.Track, item.Data, local, true, pastedId);
            if (pastedId != null)
                groupRemap.Add(item.SourceToken, sceneId != null ? SceneKeyToken(sceneId, item.Track, pastedId) :
                    actorId != null ? TimelineKeyReference.Actor(actorId, item.Track, pastedId) : TimelineKeyId(item.Track, pastedId));
            if (data is BoneClipboardKey { RenderedCapture: true } bone)
            {
                var takeId = pastedTakeIds[SourceTake(item.ActorId, bone)];
                ActorBoneTakeRange? range = null;
                if (bone.TakeRange is { } source)
                {
                    range = new(takeId, MapBoneTime(source.StartTime, item.SourceRate), MapBoneTime(source.EndTime, item.SourceRate));
                    if (!float.IsFinite(range.StartTime) || !float.IsFinite(range.EndTime) || range.EndTime < range.StartTime)
                    { TimelineKeyClipboardStatus = "粘贴后的 Take 时间范围无效。"; return false; }
                }
                data = bone with { RenderedTakeId = takeId, TakeRange = range };
            }
            staged.Add(item with { ActorId = actorId, Data = data, DirectorTime = target, SceneObjectId = sceneId });
        }
        if (replaceTrack is "camera" or "root" or "actor")
            PreserveCopiedCutGuards(staged, replaceTrack == "camera" ? "camera" : "root");
        if (cameraSeamTail != null)
        {
            var incoming = staged.Select(item => item.Data).OfType<CameraKeyframe>().MinBy(key => key.Time)!;
            var from = CloneCameraFrame(cameraSeamTail);
            var to = CloneCameraFrame(incoming);
            // The unpasted actor track keeps playing across the one-frame seam.
            // Sample the follow offset at the original and staged camera times.
            var follow = new CameraFollowSampleCache();
            ApplyActorRootFollow(from, null, follow);
            ApplyActorRootFollow(to, null, follow);
            seamOffset = from.Position - to.Position;
        }
        if (seamOffset != Vector3.Zero)
        {
            var movedBindings = staged.Where(item => item.Data is ActorRootKeyframe)
                .Select(item => item.ActorId == null ? ActorTimeline.Binding : actorTargets[item.ActorId].Binding).ToArray();
            foreach (var item in staged)
            {
                bool valid = true;
                if (item.Data is ActorRootKeyframe root)
                {
                    root.Position += seamOffset;
                    valid = ActorRootKeyframe.IsFinitePosition(root.Position);
                }
                else if (item.Data is CameraKeyframe camera)
                {
                    bool moveAnchor = camera.FollowActorRoot && camera.FollowActorBinding is { } binding &&
                        movedBindings.Any(rootBinding => SameActorBinding(rootBinding, binding));
                    valid = CanTranslateGroupCamera(camera, seamOffset, moveAnchor);
                    if (valid) TranslateGroupCamera(camera, seamOffset, moveAnchor);
                }
                if (valid) continue;
                TimelineKeyClipboardStatus = "拼接后的空间坐标无效，未粘贴。";
                return false;
            }
        }
        var rootTrackOffset = targetActorId != null && replaceTrack is "root" or "actor" ? clipboardRootTrackOffset : null;
        if (rootTrackOffset is { } offset &&
            staged.Any(item => item.Data is ActorRootKeyframe root && !ActorRootKeyframe.IsFinitePosition(root.Position + offset)))
        {
            TimelineKeyClipboardStatus = "根位移轨道的世界坐标无效，未粘贴。";
            return false;
        }
        var replacedBones = new HashSet<(string? Role, string Key)>();
        bool exactMarker = boneAnchor.HasValue || planCamera && (rootAnchor.HasValue || cameraMarker.HasValue);
        if (replaceTrack == null && (replaceOverlaps || scopedEdit) &&
            !MatchClipboardBoneKeys(staged, actorTargets, exactMarker, scopedKeys && exactMarker && !boneAnchor.HasValue ? directorTime : null, replaceOverlaps, replacedBones))
        {
            TimelineKeyClipboardStatus = replaceOverlaps ? "骨骼关键帧无法一一匹配，请检查目标时间，未粘贴。" : "目标轨道时间已有关键帧，未粘贴。";
            return false;
        }
        var rootPlans = new List<(string? Role, ActorTimeline Timeline, List<ActorRootKeyframe> Keys)>();
        if (planCamera && !PlanPastedRootKeys(staged, actorTargets, exactMarker, exactMarker && !rootAnchor.HasValue ? directorTime : null, replaceOverlaps, rootPlans))
        {
            TimelineKeyClipboardStatus = "根位移键的目标时间重叠或无法唯一匹配，未粘贴。";
            return false;
        }
        var cameraPlans = new List<CameraLaneEdit>();
        if (planCamera && !PlanCameraKeyPaste(staged, exactMarker, cameraMarker?.Lane, directorTime, replaceOverlaps, cameraPlans))
        {
            TimelineKeyClipboardStatus = "相机键的目标时间重叠或无法唯一匹配，未粘贴。";
            return false;
        }
        var stagedTimes = staged.Select(ClipboardOccupiedKey).GroupBy(key => (key.ActorId, key.Lane))
            .ToDictionary(group => group.Key, group => group.Select(key => key.Time).Order().ToArray());
        foreach (var (lane, times) in stagedTimes)
        {
            bool exactTime = replaceTrack != null || lane.Lane.StartsWith("bones:", StringComparison.Ordinal) || scopedKeys ||
                worldKeyPaste && (lane.Lane == "root" || IsCameraKeyLane(lane.Lane));
            for (int i = 1; i < times.Length; i++)
                if (exactTime ? times[i] == times[i - 1] : times[i] - times[i - 1] < .0005f)
                { TimelineKeyClipboardStatus = "选区包含映射后重叠的帧，未粘贴。"; return false; }
        }
        if (!scopedEdit && replaceTrack == null && !replaceOverlaps && EnumerateClipboardOccupiedKeys().Any(key =>
                (!worldKeyPaste || (key.Lane != "root" && !IsCameraKeyLane(key.Lane))) &&
                stagedTimes.TryGetValue((key.ActorId, key.Lane), out var times) && HasClipboardTime(times, key.Time)))
        { TimelineKeyClipboardStatus = "目标轨道时间已有关键帧，未粘贴。"; return false; }
        if (groupTree != null && GroupPasteOverlapsExistingGroup(staged))
        {
            TimelineKeyClipboardStatus = "目标组在同一轨道的时间区间重叠，未粘贴。";
            return false;
        }
        if (!TryPlanRenderedPaste(staged, actorTargets, replaceTrack, replaceOverlaps, out var takeRanges))
        {
            TimelineKeyClipboardStatus = "渲染 Take 的区间与同一演员的同一骨骼冲突，未粘贴。";
            return false;
        }
        if (worldKeyPaste) return PasteWorldKeys(staged, cameraPlans, rootPlans, actorTargets, replaceOverlaps);
        var boneHistory = scopedEdit ? CaptureBonePaste(staged, actorTargets, replacedBones, replaceTrack) : null;
        if (groupTree != null && groupTree.Any(group => group.Members.Any(member => !groupRemap.ContainsKey(member))))
            return false;
        bool peerAnimationPaste = groupTree == null && replaceTrack == null && !replaceOverlaps &&
            (IsActorWorkspaceRecording || IsActorRecording || IsNativeBoneRecording || IsActorPoseRecording) &&
            staged.All(item => item.Track is "anim" or "gaze" && item.ActorId is { } id &&
                CanEditPeerAnimationDuringCapture(actorTargets[id]));
        if (peerAnimationPaste)
        {
            PushEditorUndoSnapshot(CapturePeerAnimationPaste(staged.Select(item => item.ActorId!).Distinct()), clearRedo: true);
        }
        else if (boneHistory == null || groupTree != null)
        {
            if (staged.Any(item => item.SceneObjectId == null)) StopTimelineForEdit();
            CaptureCurrentEditorsToSelectedWorkspaceEntry();
            if (targetActorId != null && replaceTrack is "actor" or "root")
                PushEditorUndoSnapshot(CaptureActorTrackPaste(actorTargets[targetActorId], replaceTrack == "actor"), clearRedo: true);
            else PushTimelineUndoSnapshot(includeWorkspace: true, actorScope: targetActorId);
        }
        if (groupTree != null)
        {
            string parent = NewKeyframeId();
            foreach (var source in groupTree)
            {
                var group = source.Clone();
                group.Id = NewKeyframeId();
                group.ParentId = groupTree.Length > 1 ? parent : null;
                // A pasted clip starts from its copied effective values at the new placement.
                group.ParentTimeScale = 1;
                group.ParentTimeShift = 0;
                group.ParentClockRates = null;
                group.ParentPositionOffset = Vector3.Zero;
                group.Members = source.Members.Select(member => groupRemap[member]).ToList();
                timelineKeyGroups.Add(group);
            }
        }
        ActorAnimationTimeline Destination(string? role) => scopedEdit
            ? BoneEditTimeline(role, actorTargets)
            : role == null ? ActorAnimationTimeline : actorTargets[role].AnimationTimeline;
        if (replaceTrack != null && bonesOnly)
        {
            var target = Destination(targetActorId);
            target.BoneTracks.RemoveAll(track => replaceTrack == ActorBoneLanes.All || ActorBoneLanes.For(track) == replaceTrack);
            if (replaceTrack is ActorBoneLanes.All or ActorBoneLanes.Rendered) target.RenderedBoneTakes.Clear();
        }
        else if (replaceTrack != null)
        {
            ReplaceTimelineTrackContents(replaceTrack, targetActorId, preserveRace: replaceTrack == "actor");
            if (rootTrackOffset is { } copiedOffset && targetActorId != null)
                actorTargets[targetActorId].RootTimeline.AuthoredPositionOffset = copiedOffset;
        }
        else if (replaceOverlaps)
        {
            if (!scopedEdit)
                foreach (var item in staged.Where(item => item.Data is not BoneClipboardKey)) RemoveClipboardOverlap(item);
            foreach (var actor in staged.Where(item => item.Data is BoneClipboardKey).GroupBy(item => item.ActorId))
            {
                var timeline = Destination(actor.Key);
                var lanes = actor.Select(item => (BoneClipboardKey)item.Data).Select(b => (b.Bone, b.RenderedCapture)).ToHashSet();
                var emptied = new HashSet<string>(StringComparer.Ordinal);
                timeline.BoneTracks.RemoveAll(track =>
                {
                    if (!lanes.Contains((track.Bone, track.RenderedCapture)) ||
                        track.Keyframes.RemoveAll(key => replacedBones.Contains((actor.Key, key.Id))) == 0) return false;
                    track.InvalidateSampleIndex();
                    if (track.Keyframes.Count != 0) return false;
                    if (track.RenderedCapture) emptied.Add(track.RenderedTakeId);
                    return true;
                });
                emptied.ExceptWith(timeline.BoneTracks.Where(track => track.RenderedCapture).Select(track => track.RenderedTakeId));
                timeline.RenderedBoneTakes.RemoveAll(range => emptied.Contains(range.Id));
            }
        }
        foreach (var (owner, range) in takeRanges)
        {
            var timeline = Destination(owner);
            int index = timeline.RenderedBoneTakes.FindIndex(old => old.Id == range.Id);
            if (index < 0) timeline.RenderedBoneTakes.Add(range);
            else timeline.RenderedBoneTakes[index] = range;
        }
        foreach (var group in staged.Where(item => item.Data is BoneClipboardKey)
                     .GroupBy(item => { var b = (BoneClipboardKey)item.Data; return (item.ActorId, b.Bone, b.RenderedCapture, b.RenderedTakeId); }))
        {
            var id = group.Key;
            var timeline = Destination(id.ActorId);
            var track = timeline.BoneTracks.Find(t => t.Bone == id.Bone && t.RenderedCapture == id.RenderedCapture &&
                t.RenderedTakeId == id.RenderedTakeId);
            if (track == null)
            {
                track = new() { Bone = id.Bone, RenderedCapture = id.RenderedCapture, RenderedTakeId = id.RenderedTakeId };
                timeline.BoneTracks.Add(track);
            }
            track.Keyframes.AddRange(group.Select(item => ((BoneClipboardKey)item.Data).Key));
            track.Keyframes.Sort(static (left, right) => left.Time.CompareTo(right.Time));
            track.InvalidateSampleIndex();
        }
        if (boneHistory != null)
        {
            CommitCameraKeyEdits(cameraPlans);
            foreach (var plan in rootPlans) plan.Timeline.Keyframes = plan.Keys;
            foreach (var role in boneHistory.Roles) SyncEditedBoneTracks(role.Scope);
            if (replaceTrack != null) NormalizeImportedTimelineKeyGroups();
            if (groupTree == null) PushEditorUndoSnapshot(boneHistory, clearRedo: true);
            if (boneHistory.Roles.Length != 0) RefreshAfterBoneTrackEdit(editedRoots: rootPlans.Select(plan => plan.Role));
            RefreshEditedCameraKeys(cameraPlans);
            TimelineKeyClipboardStatus = $"已粘贴 {staged.Count} 个关键帧。";
            return true;
        }
        var sceneTargets = new HashSet<SceneObjectEntry>();
        foreach (var item in staged.Where(item => item.Data is not BoneClipboardKey))
        {
            if (item.SceneObjectId is { } id && sceneObjects.Find(x => x.Id == id) is { } entry)
            {
                if (item.Data is SceneObjectFrame frame) ClipboardSceneFrames(item, entry).Add(frame);
                if (item.Data is SceneObjectCue cue) entry.Cues.Add(cue);
                sceneTargets.Add(entry);
                continue;
            }
            var actor = item.ActorId == null ? null : actorTargets[item.ActorId];
            ActorTimeline root = actor?.RootTimeline ?? ActorTimeline;
            ActorAnimationTimeline animation = actor?.AnimationTimeline ?? ActorAnimationTimeline;
            switch (item.Track)
            {
                case "world": WorldTimeline.Keyframes.Add((WorldKeyframe)item.Data);break;
                case "camera": CameraTimeline.Keyframes.Add((CameraKeyframe)item.Data); break;
                case "lens": CameraTimeline.LensKeyframes.Add((CameraLensKeyframe)item.Data); break;
                case "fov": CameraTimeline.FovKeyframes.Add((CameraLensKeyframe)item.Data); break;
                case "distance": CameraTimeline.DistanceKeyframes.Add((CameraLensKeyframe)item.Data); break;
                case "dof": CameraTimeline.DofKeyframes.Add((CameraDofKeyframe)item.Data); break;
                case "root": root.Keyframes.Add((ActorRootKeyframe)item.Data); break;
                case "anim": animation.Keyframes.Add((ActorAnimationKeyframe)item.Data); break;
                case "params": animation.ParameterKeyframes.Add((ActorParameterKeyframe)item.Data); break;
                case "race": animation.RaceKeyframes.Add((ActorRaceKeyframe)item.Data); break;
                case "lip": animation.LipKeyframes.Add((ActorLipKeyframe)item.Data); break;
                case "gaze": animation.GazeKeyframes.Add((ActorGazeKeyframe)item.Data); break;
                case "native_eye": animation.NativeEyeKeyframes.Add((NativeEyeKeyframe)item.Data); break;
                case "vfx": animation.VfxEvents.Add((ActorVfxEventKeyframe)item.Data); break;
            }
        }
        foreach (var actor in ActorWorkspaceEntries)
        {
            actor.RootTimeline.Keyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
            actor.AnimationTimeline.Keyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
            actor.AnimationTimeline.LipKeyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
            actor.AnimationTimeline.GazeKeyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
            actor.AnimationTimeline.NativeEyeKeyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
            actor.AnimationTimeline.ParameterKeyframes.Sort((a,b) => a.Time.CompareTo(b.Time));
            actor.AnimationTimeline.RaceKeyframes.Sort((a,b)=>a.Time.CompareTo(b.Time));
            actor.AnimationTimeline.VfxEvents.Sort((a, b) => a.Time.CompareTo(b.Time));
        }
        foreach (var entry in sceneTargets)
        {
            entry.Normalize();
            EvaluateSceneObject(entry, SceneOutputTime);
        }
        WorldTimeline.Keyframes.Sort((a,b)=>a.Time.CompareTo(b.Time));
        if (ActorWorkspaceEntries.Count > 0) RefreshCurrentEditorsFromSelectedWorkspace();
        AfterTimelineBulkEdit(membershipChanged: replaceTrack != null || replaceOverlaps);
        TimelineKeyClipboardStatus = $"已粘贴 {staged.Count} 个关键帧。";
        return true;
    }

    private bool GroupPasteOverlapsExistingGroup(List<ClipboardKey> staged)
    {
        // Match the same lane domains used by the group retimer, including owner and channel.
        string Domain(ClipboardKey item)
        {
            var lane = ClipboardOccupiedKey(item).Lane;
            if (item.SceneObjectId != null)
                return $"scene:{item.SceneObjectId}:{(item.ScenePartId is { } part ? $"part:{part}" : lane == "scene-transform" ? "transform" : "cue")}";
            if (!IsActorClipboardTrack(item.Track)) return lane;
            string? detail = item.Track is "root" or "lip" or "native_eye" or "race" or "vfx" ? null : lane;
            return $"actor:{item.ActorId}:{item.Track}:{detail}";
        }

        return TimelineGroupRangesOverlap(staged.Select(key => (Domain(key), key.DirectorTime)), TimelineKeyTimes());
    }

    private static bool HasClipboardTime(float[] sortedTimes, float time)
    {
        int i = Array.BinarySearch(sortedTimes, time);
        if (i >= 0) return true;
        i = ~i;
        return (i > 0 && time - sortedTimes[i - 1] < .0005f) ||
            (i < sortedTimes.Length && sortedTimes[i] - time < .0005f);
    }

    // Whole-track replacement stays at the source's absolute scene time.
    // Avoid rounding through the displayed cursor, especially immediately before a cut.
    private static float MapTrackTime(float time, float sourceRate, float targetRate) =>
        sourceRate == targetRate ? time : (float)((double)time * targetRate / sourceRate);

    private void PreserveCopiedCutGuards(List<ClipboardKey> staged, string lane)
    {
        int previous = -1;
        for (int i = 0; i < staged.Count; i++)
        {
            if (staged[i].Track != lane || staged[i].Data is not ITimedKeyframe key) continue;
            if (previous >= 0 && staged[previous].Data is ITimedKeyframe guard &&
                key.Time > 0 && guard.Time == key.Time && IsCutKey(key) && !IsCutKey(guard) &&
                timelineKeyClipboard[previous].Data is ITimedKeyframe originalGuard &&
                timelineKeyClipboard[i].Data is ITimedKeyframe originalCut &&
                originalGuard.Time == MathF.BitDecrement(originalCut.Time))
            {
                // A change of rate can round both sides of a cut to the same float.
                guard.Time = MathF.BitDecrement(key.Time);
            }
            previous = i;
        }

        static bool IsCutKey(ITimedKeyframe key) => key switch
        {
            CameraKeyframe camera => camera.Kind == CameraKeyframeKind.Cut || camera.Interpolation == KeyframeInterpolationMode.Cut,
            ActorRootKeyframe root => root.Interpolation == KeyframeInterpolationMode.Cut,
            _ => false
        };
    }

    private bool TryPlanRenderedPaste(List<ClipboardKey> staged, IReadOnlyDictionary<string, TimelineActorEntity> actors,
        string? replaceTrack, bool replaceOverlaps, out List<(string? ActorId, ActorBoneTakeRange Range)> ranges)
    {
        ranges = new();
        var byActor = staged.Select((item, index) => (item.ActorId, Index: index, Bone: item.Data as BoneClipboardKey))
            .Where(x => x.Bone is { RenderedCapture: true }).GroupBy(x => x.ActorId);
        foreach (var batch in byActor)
        {
            var timeline = BoneEditTimeline(batch.Key, actors);
            var saved = timeline.RenderedBoneTakes.ToDictionary(range => range.Id, StringComparer.Ordinal);
            var existing = timeline.BoneTracks.Where(track => track.RenderedCapture && track.Keyframes.Count > 0 &&
                    replaceTrack is not ("actor" or ActorBoneLanes.All or ActorBoneLanes.Rendered))
                .GroupBy(track => (Id: track.RenderedTakeId, Legacy: string.IsNullOrEmpty(track.RenderedTakeId) ? (ActorBoneId?)track.Bone : null))
                .Select(group => (Range: saved.GetValueOrDefault(group.Key.Id) ?? new ActorBoneTakeRange(group.Key.Id,
                        group.Min(t => t.Keyframes.Min(k => k.Time)), group.Max(t => t.Keyframes.Max(k => k.Time))),
                    Bones: group.Select(t => t.Bone).ToHashSet(), Tracks: group.ToArray())).ToArray();
            var incoming = new List<RenderedSpan>();
            foreach (var take in batch.GroupBy(x => x.Bone!.RenderedTakeId))
            {
                var times = take.GroupBy(x => x.Bone!.Bone).ToDictionary(g => g.Key, g => g.Select(x => x.Bone!.Key.Time).Order().ToArray());
                float first = times.Values.Min(t => t[0]), last = times.Values.Max(t => t[^1]);
                var source = take.First().Bone!;
                bool matched = take.Any(x => x.Bone!.TimeBeforeSnap.HasValue);
                // An inserted copy carries the original duration. A fragment overwriting a key uses the target Take's duration.
                var savedRange = source.IsFragment && matched ? null : source.TakeRange;
                var range = savedRange ?? new ActorBoneTakeRange(take.Key, first, last);
                if (savedRange != null && matched)
                {
                    // Preserve the durations before the first key and after the last when a replacement snaps.
                    float requestedFirst = take.Min(x => x.Bone!.TimeBeforeSnap ?? x.Bone.Key.Time);
                    float requestedLast = take.Max(x => x.Bone!.TimeBeforeSnap ?? x.Bone.Key.Time);
                    range = range with {
                        StartTime = (float)((double)range.StartTime + ((double)first - requestedFirst)),
                        EndTime = (float)((double)range.EndTime + ((double)last - requestedLast))
                    };
                }
                if (!float.IsFinite(range.StartTime) || !float.IsFinite(range.EndTime) || range.StartTime < 0 ||
                    range.StartTime > first || range.EndTime < last) return false;
                incoming.AddRange(times.Keys.Select(bone => new RenderedSpan(bone, range, true)));
                ActorBoneTakeRange? retained = null;
                var previousOwners = new List<RenderedSpan>();
                foreach (var old in existing)
                {
                    if (old.Range.StartTime > range.EndTime || old.Range.EndTime < range.StartTime ||
                        !old.Bones.Overlaps(times.Keys)) continue;
                    if (!replaceOverlaps) return false;
                    var intersection = old.Range with {
                        StartTime = Math.Max(old.Range.StartTime, range.StartTime), EndTime = Math.Min(old.Range.EndTime, range.EndTime)
                    };
                    foreach (var bone in times.Keys)
                        if (old.Bones.Contains(bone)) previousOwners.Add(new(bone, intersection, true));
                    bool replacesWholeTake = range.StartTime <= old.Range.StartTime && range.EndTime >= old.Range.EndTime &&
                        old.Tracks.All(track => times.TryGetValue(track.Bone, out var at) && track.Keyframes.All(key => Array.BinarySearch(at, key.Time) >= 0));
                    if (replacesWholeTake) continue;
                    // A partial replacement edits the existing owner and preserves its authored hold.
                    if (retained != null || range.StartTime < old.Range.StartTime || range.EndTime > old.Range.EndTime ||
                        !old.Bones.IsSupersetOf(times.Keys)) return false;
                    retained = old.Range;
                }
                if (HasRenderedTakeConflict(previousOwners)) return false;
                if (retained != null)
                {
                    foreach (var key in take)
                        staged[key.Index] = staged[key.Index] with { Data = key.Bone! with { RenderedTakeId = retained.Id, TakeRange = retained } };
                }
                var output = retained ?? range;
                if (!string.IsNullOrEmpty(output.Id) && !ranges.Any(item => item.ActorId == batch.Key && item.Range.Id == output.Id))
                    ranges.Add((batch.Key, output));
            }
            if (HasRenderedTakeConflict(incoming)) return false;
        }
        return true;
    }

    private void RemoveClipboardOverlap(ClipboardKey item)
    {
        var actor=item.ActorId==null?null:ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==item.ActorId);
        var root=actor?.RootTimeline??ActorTimeline;var animation=actor?.AnimationTimeline??ActorAnimationTimeline;
        switch(item.Data)
        {
            case SceneObjectFrame frame:
                if (sceneObjects.Find(x => x.Id == item.SceneObjectId) is { } entry)
                    (item.ScenePartId is { } part ? entry.PartTracks?.GetValueOrDefault(part) : entry.Keys)
                        ?.RemoveAll(k => Math.Abs(k.Time - frame.Time) < .0005f);
                break;
            case SceneObjectCue cue:
                sceneObjects.Find(x => x.Id == item.SceneObjectId)?.Cues.RemoveAll(k => Math.Abs(k.Time - cue.Time) < .0005f);
                break;
            case WorldKeyframe key:WorldTimeline.Keyframes.RemoveAll(k=>k.IsEnvironmentLane==key.IsEnvironmentLane&&Math.Abs(k.Time-key.Time)<.0005f);break;
            case CameraKeyframe key:CameraTimeline.Keyframes.RemoveAll(k=>Math.Abs(k.Time-key.Time)<.0005f);break;
            case CameraDofKeyframe key:CameraTimeline.DofKeyframes.RemoveAll(k=>Math.Abs(k.Time-key.Time)<.0005f);break;
            case CameraLensKeyframe key:
                var list=item.Track=="fov"?CameraTimeline.FovKeyframes:item.Track=="distance"?CameraTimeline.DistanceKeyframes:CameraTimeline.LensKeyframes;
                list.RemoveAll(k=>Math.Abs(k.Time-key.Time)<.0005f);break;
            case ActorRootKeyframe key:root.Keyframes.RemoveAll(k=>Math.Abs(k.Time-key.Time)<.0005f);break;
            case ActorAnimationKeyframe key: animation.Keyframes.RemoveAll(k => k.Slot == key.Slot && k.Blend == key.Blend && Math.Abs(k.Time - key.Time) < .0005f); break;
            case ActorLipKeyframe key:animation.LipKeyframes.RemoveAll(k=>Math.Abs(k.Time-key.Time)<.0005f);break;
            case ActorGazeKeyframe key:animation.GazeKeyframes.RemoveAll(k=>k.Channel==key.Channel&&Math.Abs(k.Time-key.Time)<.0005f);break;
            case NativeEyeKeyframe key:animation.NativeEyeKeyframes.RemoveAll(k=>Math.Abs(k.Time-key.Time)<.0005f);break;
            case ActorParameterKeyframe key:animation.ParameterKeyframes.RemoveAll(k=>k.Channel==key.Channel&&Math.Abs(k.Time-key.Time)<.0005f);break;
            case ActorRaceKeyframe key:animation.RaceKeyframes.RemoveAll(k=>Math.Abs(k.Time-key.Time)<.0005f);break;
            case ActorVfxEventKeyframe key:animation.VfxEvents.RemoveAll(k=>Math.Abs(k.Time-key.Time)<.0005f);break;
        }
    }

    private IEnumerable<(string? ActorId, string Lane, float Time)> EnumerateClipboardOccupiedKeys()
    {
        foreach (var entry in sceneObjects)
        {
            foreach (var frame in entry.Keys) yield return (entry.Id, "scene-transform", frame.Time);
            foreach (var cue in entry.Cues) yield return (entry.Id, "scene-cue", cue.Time);
            if (entry.PartTracks is { } parts)
                foreach (var (part, keys) in parts)
                    foreach (var key in keys) yield return (entry.Id, ScenePartLane + "/" + part, key.Time);
        }
        foreach(var key in WorldTimeline.Keyframes)yield return(null,key.IsEnvironmentLane ? "environment" : "world",key.Time);
        foreach (var key in CameraTimeline.Keyframes) yield return (null, "camera", key.Time);
        foreach (var key in CameraTimeline.LensKeyframes) yield return (null, "lens", key.Time);
        foreach (var key in CameraTimeline.FovKeyframes) yield return (null, "fov", key.Time);
        foreach (var key in CameraTimeline.DistanceKeyframes) yield return (null, "distance", key.Time);
        foreach (var key in CameraTimeline.DofKeyframes) yield return (null, "dof", key.Time);
        IEnumerable<(string?, ActorTimeline, ActorAnimationTimeline)> actors = ActorWorkspaceEntries.Count == 0
            ? new[] { ((string?)null, ActorTimeline, ActorAnimationTimeline) }
            : ActorWorkspaceEntries.Select(actor => actor.Id == SelectedActorWorkspaceEntry?.Id && !IsActorWorkspaceRecording
                ? ((string?)actor.Id, ActorTimeline, ActorAnimationTimeline)
                : ((string?)actor.Id, actor.RootTimeline, actor.AnimationTimeline));
        foreach (var (id, root, animation) in actors)
        {
            foreach (var key in root.Keyframes) yield return (id, "root", key.Time);
            foreach (var key in animation.Keyframes) yield return (id, ClipboardAnimationLane(key), key.Time);
            foreach (var key in animation.LipKeyframes) yield return (id, "lip", key.Time);
            foreach (var key in animation.GazeKeyframes) yield return (id, "gaze:" + key.Channel, key.Time);
            foreach (var key in animation.NativeEyeKeyframes) yield return (id, "native_eye", key.Time);
            foreach (var key in animation.VfxEvents) yield return (id, "vfx", key.Time);
            foreach (var key in animation.ParameterKeyframes) yield return (id, "params:" + key.Channel, key.Time);
            foreach(var key in animation.RaceKeyframes) yield return(id,"race",key.Time);
            foreach (var track in animation.BoneTracks)
            {
                // Rendered Take occupancy also includes the held time between keys.
                if (track.RenderedCapture) continue;
                foreach (var key in track.Keyframes) yield return (id, ClipboardBoneLane(track.Bone, false), key.Time);
            }
        }
    }

    private static (string? ActorId, string Lane, float Time) ClipboardOccupiedKey(ClipboardKey item) => item.Data switch
    {
        SceneObjectFrame frame => (item.SceneObjectId, item.ScenePartId is { } part ? ScenePartLane + "/" + part : item.Track, frame.Time),
        SceneObjectCue cue => (item.SceneObjectId, item.Track, cue.Time),
        WorldKeyframe key => (null,key.IsEnvironmentLane ? "environment" : "world",key.Time),
        ActorAnimationKeyframe key => (item.ActorId, ClipboardAnimationLane(key), key.Time),
        ActorGazeKeyframe key => (item.ActorId, "gaze:" + key.Channel, key.Time),
        NativeEyeKeyframe key => (item.ActorId, "native_eye", key.Time),
        ActorRootKeyframe key => (item.ActorId, item.Track, key.Time),
        ActorLipKeyframe key => (item.ActorId, item.Track, key.Time),
        ActorVfxEventKeyframe key => (item.ActorId, item.Track, key.Time),
        ActorParameterKeyframe key => (item.ActorId, item.Track + ":" + key.Channel, key.Time),
        ActorRaceKeyframe key => (item.ActorId,"race",key.Time),
        BoneClipboardKey bone => (item.ActorId, ClipboardBoneLane(bone.Bone, bone.RenderedCapture), bone.Key.Time),
        CameraKeyframe key => (null, item.Track, key.Time),
        CameraLensKeyframe key => (null, item.Track, key.Time),
        CameraDofKeyframe key => (null, item.Track, key.Time),
        _ => throw new InvalidOperationException("Unsupported clipboard key.")
    };

    private static string ClipboardAnimationLane(ActorAnimationKeyframe key) => (key.Blend ? "blend:" : "anim:") + key.Slot;

    private static string ClipboardBoneLane(ActorBoneId bone, bool rendered) =>
        $"bones:{(rendered ? "rendered" : "pose")}:{(int)bone.Slot}:{bone.Partial}:{bone.Name}";


    private static bool IsActorClipboardTrack(string track) => track is "root" or "anim" or "lip" or "gaze" or "native_eye" or "vfx" or "params" or "race" or "bones";

    private static object CloneClipboardFrame(string track, object source, float time, bool newId, string? pastedId = null)
    {
        string id = newId ? pastedId ?? NewKeyframeId() : string.Empty;
        switch (track)
        {
            case "scene-transform":
            case ScenePartLane: { var key = ((SceneObjectFrame)source).Clone(); key.Time = time; if (newId) key.Id = id; return key; }
            case "scene-cue": { var key = ((SceneObjectCue)source).Clone(); key.Time = time; if (newId) key.Id = id; return key; }
            case "world": {var key=WorldTimeline.CloneKey((WorldKeyframe)source);key.Time=time;if(newId)key.Id=id;return key;}
            case "camera": { var key = CloneCameraFrame((CameraKeyframe)source); key.Time = time; if (newId) key.Id = id; return key; }
            case "lens" or "fov" or "distance": { var key = CloneCameraLensFrame((CameraLensKeyframe)source); key.Time = time; if (newId) key.Id = id; return key; }
            case "dof": { var key = CloneCameraDofFrame((CameraDofKeyframe)source); key.Time = time; if (newId) key.Id = id; return key; }
            case "root": { var key = CloneActorFrame((ActorRootKeyframe)source); key.Time = time; if (newId) key.Id = id; return key; }
            case "params": { var key = ((ActorParameterKeyframe)source).Clone(); key.Time = time; if (newId) key.Id = id; return key; }
            case "race": { var key=((ActorRaceKeyframe)source).Clone();key.Time=time;if(newId)key.Id=id;return key; }
            case "bones":
                var bone = (BoneClipboardKey)source;
                return bone with { Key = bone.Key with { Time = time, Id = newId ? id : bone.Key.Id } };
            case "anim": { var key = CloneActorAnimationFrame((ActorAnimationKeyframe)source); key.Time = time; if (newId) key.Id = id; return key; }
            case "lip": { var key = CloneActorLipFrame((ActorLipKeyframe)source); key.Time = time; if (newId) key.Id = id; return key; }
            case "gaze": { var key = CloneActorGazeFrame((ActorGazeKeyframe)source); key.Time = time; if (newId) key.Id = id; return key; }
            case "native_eye": { var key = CloneNativeEye((NativeEyeKeyframe)source); key.Time = time; if (newId) key.Id = id; return key; }
            case "vfx": { var key = CloneActorVfxFrame((ActorVfxEventKeyframe)source); key.Time = time; if (newId) key.Id = id; return key; }
            default: throw new InvalidOperationException("Unsupported clipboard track.");
        }
    }
}
