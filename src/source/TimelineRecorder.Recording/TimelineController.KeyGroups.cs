using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private sealed record TimelineKeyTimeEntry(string[] Tokens, string Domain, float StoredTime, float Scale = 1, float? Speed = null)
    {
        public float Time => Math.Max(0, StoredTime) / Scale;
    }

    private sealed record GroupKeyTiming(string Domain, float StoredTime, float? Speed);
    private sealed record GroupTimeHistory(Dictionary<string, GroupKeyTiming> Keys,
        Dictionary<(string? Role, string Take), ActorBoneTakeRange> Ranges, bool CheckGroupCollisions,
        Dictionary<string, (float Scale, float Shift, TimelineParentClockRates? Rates)>? ParentTiming = null) : EditorUndoSnapshot;

    internal enum ParentTimingFailure { None, MissingRates, RatesChanged, GroupOverlap }

    internal ParentTimingFailure TimelineParentTimingFailure { get; private set; }
    internal bool TimelineGroupPointerOverlap { get; private set; }

    internal IReadOnlyList<TimelineKeyGroup> TimelineKeyGroups => timelineKeyGroups;

    private List<TimelineKeyGroup> ArchiveTimelineKeyGroups(IReadOnlyList<TimelineActorEntity> actors) =>
        timelineKeyGroups.Select(group =>
        {
            var clone = group.Clone();
            clone.Members = clone.Members.Select(token =>
            {
                var parts = token.Split(':');
                if (parts.Length != 4 || parts[0] != "actor") return token;
                string actorId;
                try { actorId = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])); }
                catch (FormatException) { return token; }
                int slot = actors.ToList().FindIndex(actor => actor.Id == actorId) + 1;
                return slot > 0 ? $"actor-slot:{slot}:{parts[2]}:{parts[3]}" : token;
            }).ToList();
            return clone;
        }).ToList();

    private static TimelineKeyGroup[] ReadSceneKeyGroups(SceneProjectFile project)
    {
        if (project.KeyGroups == null) return [];
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in project.KeyGroups)
        {
            if (group == null || string.IsNullOrWhiteSpace(group.Id) || !identities.Add(group.Id))
                throw new System.IO.InvalidDataException("Scene key groups must have unique, non-empty IDs.");
            if (group.Members == null || group.Members.Any(string.IsNullOrWhiteSpace))
                throw new System.IO.InvalidDataException($"Scene key group '{group.Id}' has missing key references.");
        }
        return project.KeyGroups.Where(group => group.Members.Count >= 2).ToArray();
    }

    private void RestoreSceneKeyGroups(IReadOnlyList<TimelineKeyGroup> groups, IReadOnlyDictionary<int, TimelineActorEntity> slots)
    {
        timelineKeyGroups.Clear();
        foreach (var group in groups)
            timelineKeyGroups.Add(RestoreTimelineKeyGroup(group, slots));
        NormalizeImportedTimelineKeyGroups();
    }

    private static TimelineKeyGroup RestoreTimelineKeyGroup(TimelineKeyGroup group, IReadOnlyDictionary<int, TimelineActorEntity> slots)
    {
        var clone = group.Clone();
        clone.Members = clone.Members.Select(token =>
        {
            var parts = token.Split(':');
            if (parts.Length != 4 || parts[0] != "actor-slot" ||
                !int.TryParse(parts[1], out int slot) || !slots.TryGetValue(slot, out var actor)) return token;
            return TimelineKeyReference.Actor(actor.Id, parts[2], parts[3]);
        }).ToList();
        return clone;
    }

    private void NormalizeImportedTimelineKeyGroups()
    {
        if (timelineKeyGroups.Count == 0) return;
        var available = TimelineKeyTimeIndex();
        var accepted = new List<TimelineKeyGroup>();
        var occupied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in timelineKeyGroups)
        {
            if (group.Members == null) continue;
            var members = group.Members.Where(token => !string.IsNullOrWhiteSpace(token)).Select(GroupMemberToken)
                .Where(available.ContainsKey).Distinct(StringComparer.Ordinal).ToList();
            if (members.Count < 2 || members.Any(occupied.Contains)) continue;
            group.Members = members;
            occupied.UnionWith(members);
            accepted.Add(group);
        }
        timelineKeyGroups.Clear();
        timelineKeyGroups.AddRange(accepted);
    }

    private string GroupMemberToken(string token)
    {
        int separator = token.IndexOf(':');
        return separator > 0 && SelectedActorWorkspaceEntry is { } selected && IsActorClipboardTrack(token[..separator])
            ? TimelineKeyReference.Actor(selected.Id, token[..separator], token[(separator + 1)..]) : token;
    }

    private void RebaseTimelineHistory(SceneProjectSections sections, IEnumerable<string> replacedActors,
        HashSet<string> sceneIds, bool hadWorkspaceActors)
    {
        var actorIds = replacedActors.ToHashSet(StringComparer.Ordinal);
        var actorPrefixes = actorIds.Select(TimelineKeyReference.ActorPrefix).ToArray();
        bool replacesLegacyActor = !hadWorkspaceActors && actorIds.Count != 0;
        bool importCamera = sections.HasFlag(SceneProjectSections.Camera);
        bool importWorld = sections.HasFlag(SceneProjectSections.World);
        bool importAudio = sections.HasFlag(SceneProjectSections.Audio);
        bool ReplacedScene(SceneObjectEntry entry) => sections.HasFlag(SceneObjectProjectSection(entry));
        if (!importCamera && !importWorld && !importAudio && actorIds.Count == 0 &&
            (sections & (SceneProjectSections.Objects | SceneProjectSections.Effects | SceneProjectSections.Lights)) == 0) return;

        var importedScene = sceneObjects.Where(ReplacedScene).Select(entry => entry.Clone()).ToArray();
        // Old snapshots can still refer to objects that were removed before importing.
        foreach (var snapshot in timelineUndoStack.Concat(timelineRedoStack).OfType<TimelineEditSnapshot>())
            sceneIds.UnionWith(snapshot.SceneObjects.Where(ReplacedScene).Select(entry => entry.Id));
        // Preserve IDs of unchecked instances if an older snapshot reused an ID.
        sceneIds.ExceptWith(sceneObjects.Where(entry => !ReplacedScene(entry)).Select(entry => entry.Id));
        var importedCamera = importCamera ? AuthoredCameraClone(CameraTimeline) : null;
        var importedWorld = importWorld ? WorldTimeline.Clone() : null;

        bool Replaced(string token)
        {
            int separator = token.IndexOf(':');
            if (separator <= 0) return false;
            string lane = token[..separator];
            if (lane == "actor") return actorPrefixes.Any(prefix => token.StartsWith(prefix, StringComparison.Ordinal));
            if (lane is "scene-transform" or "scene-cue" or ScenePartLane)
            {
                int end = token.IndexOf(':', separator + 1);
                return end > separator && sceneIds.Contains(token[(separator + 1)..end]);
            }
            return (importCamera && IsCameraKeyLane(lane)) || (importWorld && lane == "world") ||
                (replacesLegacyActor && IsActorClipboardTrack(lane));
        }

        bool ActorReplaced(string? id) => id == null ? replacesLegacyActor : actorIds.Contains(id);

        TimelineKeyGroup? RetainedGroup(TimelineKeyGroup group)
        {
            if (!group.Members.Any(Replaced)) return group;
            var retained = group.Clone();
            retained.Members.RemoveAll(Replaced);
            return retained.Members.Count >= 2 ? retained : null;
        }

        var dissolved = new HashSet<string>(StringComparer.Ordinal);
        for (int i = timelineKeyGroups.Count - 1; i >= 0; i--)
        {
            var retained = RetainedGroup(timelineKeyGroups[i]);
            if (retained == null)
            {
                dissolved.Add(timelineKeyGroups[i].Id);
                timelineKeyGroups.RemoveAt(i);
            }
            else timelineKeyGroups[i] = retained;
        }
        RewriteTimelineHistory(RetainHistory);

        (HashSet<string> Ids, (int Index, TimelineKeyGroup Group)[] Groups) KeepGroupHistory(
            HashSet<string> capturedIds, (int Index, TimelineKeyGroup Group)[] capturedGroups)
        {
            var ids = new HashSet<string>(capturedIds, StringComparer.Ordinal);
            ids.ExceptWith(dissolved);
            var retainedGroups = new List<(int Index, TimelineKeyGroup Group)>();
            foreach (var (index, group) in capturedGroups)
            {
                if (RetainedGroup(group) is not { } retained) continue;
                retainedGroups.Add((index, retained));
                ids.Add(group.Id);
            }
            return (ids, retainedGroups.ToArray());
        }

        EditorUndoSnapshot? RetainHistory(EditorUndoSnapshot snapshot)
        {
            switch (snapshot)
            {
                case PeerAnimationPasteHistory peer:
                    var timelines = peer.Timelines.Where(pair => !ActorReplaced(pair.Key)).ToDictionary(StringComparer.Ordinal);
                    return timelines.Count != 0 ? peer with { Timelines = timelines } : null;
                case ActorTrackPasteHistory trackPaste:
                    if (ActorReplaced(trackPaste.Role)) return null;
                    var (trackGroupIds, trackGroups) = KeepGroupHistory(trackPaste.GroupIds, trackPaste.Groups);
                    return trackPaste with { GroupIds = trackGroupIds, Groups = trackGroups };
                case GroupTimeHistory history when history.Keys.Keys.Any(Replaced):
                    var keys = history.Keys.Where(pair => !Replaced(pair.Key)).ToDictionary(StringComparer.Ordinal);
                    var ranges = history.Ranges.Where(pair => !ActorReplaced(pair.Key.Role)).ToDictionary();
                    return keys.Count != 0 ? history with { Keys = keys, Ranges = ranges } : null;
                case BoneTrackHistory track:
                    var (groupIds, retainedGroups) = KeepGroupHistory(track.GroupIds, track.Groups);
                    var roles = track.Roles.Where(role => !ActorReplaced(role.Scope.Role)).ToArray();
                    var camera = importCamera ? [] : track.CameraKeys;
                    if (groupIds.Count == 0 && roles.Length == 0 && camera.Length == 0) return null;
                    return track with
                    {
                        Roles = roles, CameraKeys = camera, GroupIds = groupIds,
                        Groups = retainedGroups,
                    };
                case BoneKeyHistory boneKey:
                    if (ActorReplaced(boneKey.RoleId)) return null;
                    var groups = new List<BoneKeyGroupChange>();
                    foreach (var change in boneKey.Groups)
                        if (RetainedGroup(change.Before) is { } before)
                            groups.Add(change with { Before = before, After = change.After == null ? null : RetainedGroup(change.After) });
                    return boneKey with { Groups = groups.ToArray() };
                case BoneDraftHistory draft when ActorReplaced(draft.RoleId):
                case SceneFrameEditorHistory editor when sceneIds.Contains(editor.Owner):
                    return null;
                case SceneTransferHistory transfer:
                    var entries = transfer.Entries.Where(entry => !ReplacedScene(entry) && !sceneIds.Contains(entry.Id)).ToArray();
                    return entries.Length != 0 ? transfer with { Entries = entries } : null;
                case WorldKeyHistory world:
                    var scenes = world.Scenes.Where(scene => !sceneIds.Contains(scene.Id)).ToArray();
                    var worldKeys = importWorld ? null : world.Keys;
                    var cameras = importCamera ? [] : world.Cameras;
                    var worldRoots = world.Roots.Where(root => !ActorReplaced(root.Role)).ToArray();
                    if (worldKeys == null && scenes.Length == 0 && cameras.Length == 0 && worldRoots.Length == 0) return null;
                    var (worldGroupIds, worldGroups) = KeepGroupHistory(world.GroupIds, world.Groups);
                    return world with
                    {
                        Keys = worldKeys, Scenes = scenes, Cameras = cameras, Roots = worldRoots, Weather = importWorld ? null : world.Weather,
                        GroupIds = worldGroupIds, Groups = worldGroups,
                    };
                case TimelineEditSnapshot timeline:
                    var workspace = timeline.Workspace;
                    if (actorIds.Count != 0)
                    {
                        if (workspace != null)
                            workspace = workspace with { Actors = workspace.Actors.Where(actor => !ActorReplaced(actor.Id)).ToArray() };
                        else if (sections != SceneProjectSections.None)
                            workspace = new([], []);
                    }
                    bool resetRootEditor = ActorReplaced(timeline.RootEditorRole);
                    bool resetAnimationEditor = ActorReplaced(timeline.AnimationEditorRole);
                    return timeline with
                    {
                        ActorTimeline = resetRootEditor ? new() : timeline.ActorTimeline,
                        RootEditorRole = resetRootEditor ? null : timeline.RootEditorRole,
                        ActorAnimationTimeline = resetAnimationEditor ? new() : timeline.ActorAnimationTimeline,
                        AnimationEditorRole = resetAnimationEditor ? null : timeline.AnimationEditorRole,
                        CameraTimeline = importedCamera ?? timeline.CameraTimeline,
                        World = importedWorld ?? timeline.World,
                        AudioReference = importAudio ? ReferenceAudio : timeline.AudioReference,
                        SceneObjects = timeline.SceneObjects.Where(entry => !ReplacedScene(entry)).Concat(importedScene).ToList(),
                        Workspace = workspace,
                        KeyGroups = timeline.KeyGroups.Select(RetainedGroup).OfType<TimelineKeyGroup>().ToList(),
                        BoneDrafts = timeline.BoneDrafts.Where(draft => !ActorReplaced(draft.RoleId)).ToArray(),
                    };
                default:
                    return snapshot;
            }
        }
    }

    private void ForgetGroupMember(string lane, string keyId)
    {
        if (timelineKeyGroups.Count == 0) return;
        var token = GroupMemberToken(TimelineKeyId(lane, keyId));
        foreach (var group in timelineKeyGroups) group.Members.Remove(token);
        timelineKeyGroups.RemoveAll(group => group.Members.Count < 2);
    }

    internal bool CanCreateTimelineKeyGroup(IEnumerable<string> tokens)
    {
        var selection = tokens.ToArray();
        if (selection.Any(string.IsNullOrWhiteSpace)) return false;
        var members = selection.Select(GroupMemberToken).Distinct(StringComparer.Ordinal).ToArray();
        if (members.Length < 2) return false;
        if (timelineKeyGroups.Any(group => group.Members.Intersect(members, StringComparer.Ordinal).Any())) return false;
        if (IsPoseKeySelection(members))
            return BoneGroupMembersExist(members.ToHashSet(StringComparer.Ordinal), ActorWorkspaceEntries.ToDictionary(a => a.Id, StringComparer.Ordinal));
        var available = CollectTimelineKeyTimes(members.ToHashSet(StringComparer.Ordinal));
        return members.All(available.ContainsKey);
    }

    internal bool CreateTimelineKeyGroup(IEnumerable<string> tokens)
    {
        var selection = tokens.ToArray();
        if (!CanCreateTimelineKeyGroup(selection)) return false;
        var members = selection.Select(GroupMemberToken).Distinct(StringComparer.Ordinal).ToList();
        uint[] colors = [0xFF55B9E8, 0xFFCE7CFF, 0xFF75D49D, 0xFFFFB45E, 0xFFEF7186];
        var group = new TimelineKeyGroup
        {
            Name = $"组 {timelineKeyGroups.Count + 1}",
            Color = colors[timelineKeyGroups.Count % colors.Length],
            Members = members,
        };
        // Creating a group owns only its membership. Other keys, recordings and transports may advance before undo.
        PushEditorUndoSnapshot(new BoneTrackHistory([], [group.Id], []), clearRedo: true);
        timelineKeyGroups.Add(group);
        return true;
    }

    internal bool NestTimelineKeyGroups(string firstId, string secondId)
    {
        if (firstId == secondId) return false;
        var first = timelineKeyGroups.FirstOrDefault(group => group.Id == firstId);
        var second = timelineKeyGroups.FirstOrDefault(group => group.Id == secondId);
        if (first == null || second == null || second.ParentId != null) return false;
        if (first.ParentId != null && (first.ParentTimeScale != 1 || first.ParentTimeShift != 0 ||
            first.ParentPositionOffset != Vector3.Zero)) return false;
        var affected = first.ParentId == null ? new[] { first, second } : new[] { second };
        var previous = affected.Select(group => (timelineKeyGroups.IndexOf(group), group.Clone())).ToArray();
        PushEditorUndoSnapshot(new BoneTrackHistory([], affected.Select(group => group.Id).ToHashSet(StringComparer.Ordinal), previous), clearRedo: true);
        first.ParentId ??= NewKeyframeId();
        second.ParentId = first.ParentId;
        return true;
    }

    internal bool DetachTimelineKeyGroup(string id)
    {
        var group = timelineKeyGroups.Find(item => item.Id == id);
        if (group?.ParentId is not { } parent) return false;
        var siblings = timelineKeyGroups.Where(item => item.ParentId == parent).ToArray();
        var affected = siblings.Length <= 2 ? siblings : new[] { group };
        var history = affected.Select(item => (timelineKeyGroups.IndexOf(item), item.Clone())).ToArray();
        PushEditorUndoSnapshot(new BoneTrackHistory([], affected.Select(item => item.Id).ToHashSet(StringComparer.Ordinal), history), clearRedo: true);
        foreach (var item in affected)
        {
            item.ParentId = null;
            item.ParentTimeScale = 1;
            item.ParentTimeShift = 0;
            item.ParentClockRates = null;
            item.ParentPositionOffset = Vector3.Zero;
        }
        return true;
    }

    internal bool TransformTimelineParent(string parentId, float offset, float scale)
    {
        TimelineParentTimingFailure = ParentTimingFailure.None;
        if (!float.IsFinite(offset) || !float.IsFinite(scale) || scale <= .05f || scale > 20 ||
            (offset == 0 && scale == 1)) return false;
        return EditTimelineParentTiming(parentId, offset, scale, reset: false);
    }

    internal bool ResetTimelineParentTiming(string parentId) =>
        EditTimelineParentTiming(parentId, 0, 1, reset: true);

    private bool EditTimelineParentTiming(string parentId, float offset, float scale, bool reset)
    {
        TimelineParentTimingFailure = ParentTimingFailure.None;
        var children = timelineKeyGroups.Where(group => group.ParentId == parentId).ToArray();
        if (children.Length < 2) return false;
        var current = children[0];
        if (children.Any(group => group.ParentTimeScale != current.ParentTimeScale ||
            group.ParentTimeShift != current.ParentTimeShift || group.ParentClockRates != current.ParentClockRates)) return false;

        var members = children.SelectMany(group => group.Members).ToArray();
        var rates = ReadParentClockRates(members);
        bool hasAdjustment = current.ParentTimeScale != 1 || current.ParentTimeShift != 0;
        if (hasAdjustment && current.ParentClockRates == null)
        {
            TimelineParentTimingFailure = ParentTimingFailure.MissingRates;
            return false;
        }
        if (hasAdjustment && current.ParentClockRates is { } original &&
            (rates.Root is { } root && root != original.Root ||
             rates.Animation is { } animation && animation != original.Animation ||
             rates.Camera is { } camera && camera != original.Camera))
        {
            TimelineParentTimingFailure = ParentTimingFailure.RatesChanged;
            return false;
        }
        float anchor = MinimumTimelineKeyTime(members);
        double shift = (double)offset + anchor * (1d - scale);
        float nextScale = current.ParentTimeScale * scale;
        float nextShift = (float)(current.ParentTimeShift * (double)scale + shift);
        if (reset)
        {
            if (current.ParentTimeScale == 1 && current.ParentTimeShift == 0) return false;
            scale = 1 / current.ParentTimeScale;
            shift = -current.ParentTimeShift / (double)current.ParentTimeScale;
            nextScale = 1;
            nextShift = 0;
        }
        if (!float.IsFinite(nextScale) || nextScale < .0001f || nextScale > 10000 ||
            !float.IsFinite(nextShift)) return false;

        // Single-precision authored track times can leave a small negative remainder at zero.
        float MapTime(float time)
        {
            double target = time * (double)scale + shift;
            return (float)(reset && target > -.000001 && target < 0 ? 0 : target);
        }

        if (!ApplyMixedGroupTimes(members, MapTime, scale, true, true, null, out var before, parentId)) return false;
        var oldLayer = children.ToDictionary(group => group.Id,
            group => (group.ParentTimeScale, group.ParentTimeShift, group.ParentClockRates), StringComparer.Ordinal);
        foreach (var child in children)
        {
            child.ParentTimeScale = nextScale;
            child.ParentTimeShift = nextShift;
            child.ParentClockRates = nextScale == 1 && nextShift == 0 ? null : current.ParentClockRates ?? rates;
        }
        PushEditorUndoSnapshot(before! with { ParentTiming = oldLayer }, clearRedo: true);
        return true;
    }

    private TimelineParentClockRates ReadParentClockRates(IEnumerable<string> members)
    {
        float? root = null, animation = null, camera = null;
        foreach (var token in members)
        {
            int start = token.StartsWith("actor:", StringComparison.Ordinal) ? token.IndexOf(':', 6) + 1 : 0;
            int end = token.IndexOf(':', start);
            if (end <= start) continue;
            string lane = token[start..end];
            if (lane == "root") root = ActorRootPlaybackScale;
            else if (IsActorClipboardTrack(lane)) animation = ActorAnimationPlaybackScale;
            else if (start == 0 && IsCameraKeyLane(lane)) camera = CameraPlaybackScale;
        }
        return new(root, animation, camera);
    }

    internal bool ResetTimelineParentPosition(string parentId)
    {
        var child = timelineKeyGroups.Find(group => group.ParentId == parentId);
        return child != null && TranslateTimelineGroup(parentId, true, -child.ParentPositionOffset, reset: true);
    }

    internal bool TranslateTimelineGroup(string id, bool parent, Vector3 offset, bool reset = false)
    {
        if (offset == Vector3.Zero || !ActorRootKeyframe.IsFinitePosition(offset)) return false;
        var groups = timelineKeyGroups.Where(group => parent ? group.ParentId == id : group.Id == id).ToArray();
        if (groups.Length == 0 || parent && groups.Length < 2) return false;
        var nextPosition = reset ? Vector3.Zero : groups[0].ParentPositionOffset + offset;
        if (parent && (!ActorRootKeyframe.IsFinitePosition(nextPosition) ||
            groups.Any(group => group.ParentPositionOffset != groups[0].ParentPositionOffset))) return false;
        var members = groups.SelectMany(group => group.Members).ToHashSet(StringComparer.Ordinal);
        var roots = new List<(ActorBinding Binding, ActorRootKeyframe Frame)>();
        var cameras = CameraTimeline.Keyframes.Where(key => members.Contains(TimelineKeyId("camera", key.Id))).ToArray();
        void AddRoots(ActorTimeline timeline, string? actorId, ActorBinding binding)
        {
            roots.AddRange(timeline.Keyframes.Where(key => members.Contains(PoseKeyToken(actorId, "root", key.Id)))
                .Select(key => (binding, key)));
        }
        if (ActorWorkspaceEntries.Count == 0) AddRoots(ActorTimeline, null, ActorTimeline.Binding);
        foreach (var actor in ActorWorkspaceEntries) AddRoots(GroupActorTimelines(actor).Root, actor.Id, actor.Binding);
        if (roots.Count == 0 && cameras.Length == 0) return false;
        bool MovesFollowRoot(CameraKeyframe key) => key.FollowActorRoot && key.FollowActorBinding is { } binding &&
            roots.Any(root => SameActorBinding(root.Binding, binding));

        if (roots.Any(root => !ActorRootKeyframe.IsFinitePosition(root.Frame.Position + offset)) ||
            cameras.Any(key => !CanTranslateGroupCamera(key, offset, MovesFollowRoot(key)))) return false;
        if (IsActorRecording || IsActorWorkspaceRecording || IsActorAnimationRecording || IsCameraRecording ||
            IsActorPoseRecording) return false;

        var actors = ActorWorkspaceEntries.ToDictionary(actor => actor.Id, StringComparer.Ordinal);
        var rootHistory = new List<RootKeyHistory>();
        IEnumerable<string?> roles = actors.Count == 0 ? [null] : actors.Keys;
        foreach (var role in roles)
        {
            var keys = RootEditTimeline(role, actors).Keyframes.Where(key => members.Contains(PoseKeyToken(role, "root", key.Id)));
            var ids = keys.Select(key => key.Id).ToHashSet(StringComparer.Ordinal);
            if (ids.Count != 0) rootHistory.Add(ReadRootKeyHistory(role, ids, actors));
        }
        CameraLaneHistory[] cameraHistory = cameras.Length == 0 ? [] :
            [ReadCameraKeyHistory("camera", cameras.Select(key => key.Id).ToHashSet(StringComparer.Ordinal))];
        var groupIds = parent ? groups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
        var before = CaptureWorldKeyHistory(groupIds, includeWorld: false, cameras: cameraHistory, roots: rootHistory.ToArray());
        foreach (var root in roots) root.Frame.Position += offset;
        foreach (var key in cameras) TranslateGroupCamera(key, offset, MovesFollowRoot(key));
        if (parent)
            foreach (var group in groups) group.ParentPositionOffset = nextPosition;
        foreach (var root in rootHistory)
        {
            SyncEditedRootKeys(root.Role, root.Ids);
            RefreshEditedRoot(root.Role);
        }
        RefreshEditedCameraLanes(cameras.Length == 0 ? [] : ["camera"], timelineWorldTime);
        PushEditorUndoSnapshot(before, clearRedo: true);
        return true;
    }

    private static bool CanTranslateGroupCamera(CameraKeyframe key, Vector3 offset, bool moveFollowAnchor)
    {
        bool Valid(Vector3 point) => ActorRootKeyframe.IsFinitePosition(point + offset);
        return Valid(key.Position) && Valid(key.LookAt) && (!moveFollowAnchor || Valid(key.FollowRootPosition)) &&
            (key.TrimmedIncomingCurve is not { } end ||
                Valid(end.Position) && Valid(end.LookAt) && (!moveFollowAnchor || Valid(end.FollowRootPosition)));
    }

    private static void TranslateGroupCamera(CameraKeyframe key, Vector3 offset, bool moveFollowAnchor)
    {
        Vector3 anchorOffset = moveFollowAnchor ? offset : Vector3.Zero;
        key.Position += offset;
        key.LookAt += offset;
        key.FollowRootPosition += anchorOffset;
        if (key.TrimmedIncomingCurve is { } end)
            key.TrimmedIncomingCurve = end with
            {
                Position = end.Position + offset,
                LookAt = end.LookAt + offset,
                FollowRootPosition = end.FollowRootPosition + anchorOffset,
            };
    }

    private static bool IsGroupTransformKey(string token)
    {
        int start = token.StartsWith("actor:", StringComparison.Ordinal) ? token.IndexOf(':', 6) + 1 : 0;
        int end = token.IndexOf(':', start);
        if (end <= start) return false;
        string lane = token[start..end];
        return lane is "root" or "bones" || start == 0 && IsCameraKeyLane(lane);
    }

    internal bool MoveTimelineKeyGroup(string id, float deltaSeconds, bool recordUndo = true)
    {
        TimelineGroupPointerOverlap = false;
        var group = timelineKeyGroups.FirstOrDefault(item => item.Id == id);
        if (group == null || !float.IsFinite(deltaSeconds)) return false;
        float delta = Math.Max(deltaSeconds, -MinimumTimelineKeyTime(group.Members));
        if (Math.Abs(delta) < .0001f) return false;
        return RetimeTimelineKeyGroup(group, time => Math.Max(0, time + delta),
            (time, rate) => Math.Max(0, (float)(time + (double)delta * rate)), 1, recordUndo);
    }

    internal bool ScaleTimelineKeyGroup(string id, float anchorTime, float factor, bool recordUndo = true)
    {
        TimelineGroupPointerOverlap = false;
        var group = timelineKeyGroups.FirstOrDefault(item => item.Id == id);
        if (group == null || !float.IsFinite(anchorTime) || !float.IsFinite(factor) || factor <= .05f || factor > 20f)
            return false;

        return RetimeTimelineKeyGroup(group, time => anchorTime + (time - anchorTime) * factor, MapStored, factor, recordUndo);

        float MapStored(float time, float rate)
        {
            double anchor = (double)anchorTime * rate;
            return time / rate == anchorTime ? time : (float)(anchor + (time - anchor) * factor);
        }
    }

    private bool RetimeTimelineKeyGroup(TimelineKeyGroup group, Func<float, float> mapDirector,
        Func<float, float, float> mapStored, float durationFactor, bool recordUndo)
    {
        bool usesStoredClock = group.Members.All(IsGroupTransformKey);
        string treeId = group.ParentId ?? group.Id;
        if (timelineKeyGroups.Any(other => (other.ParentId ?? other.Id) != treeId))
        {
            var selected = group.Members.ToHashSet(StringComparer.Ordinal);
            var tree = timelineKeyGroups.Where(other => (other.ParentId ?? other.Id) == treeId)
                .SelectMany(other => other.Members).ToHashSet(StringComparer.Ordinal);
            var groupedTokens = timelineKeyGroups.SelectMany(other => other.Members).ToHashSet(StringComparer.Ordinal);
            var keys = TimelineKeyTimes(groupedTokens, exactKeys: true).ToArray();
            var proposed = keys.Where(key => key.Tokens.Any(tree.Contains))
                .Select(key => (key.Domain, ProposedTime(key)));
            TimelineGroupPointerOverlap = TimelineGroupRangesOverlap(proposed, keys, treeId);
            if (TimelineGroupPointerOverlap) return false;

            float ProposedTime(TimelineKeyTimeEntry key)
            {
                if (!key.Tokens.Any(selected.Contains)) return key.Time;
                float stored = usesStoredClock ? mapStored(key.StoredTime, key.Scale) : mapDirector(key.Time) * key.Scale;
                return stored / key.Scale;
            }
        }

        return usesStoredClock
            ? EditBoneKeyTimes(group.Members, mapStored, recordUndo, includeCameraKeys: true)
            : RetimeMixedTimelineKeys(group.Members, mapDirector, durationFactor, recordUndo);
    }

    private bool RetimeMixedTimelineKeys(IEnumerable<string> members, Func<float, float> mapTime, float durationFactor,
        bool recordUndo, bool checkGroupCollisions = true)
    {
        if (!ApplyMixedGroupTimes(members, mapTime, durationFactor, recordUndo, checkGroupCollisions, null, out var before)) return false;
        if (before != null) PushEditorUndoSnapshot(before, clearRedo: true);
        return true;
    }

    private bool SwapGroupTimeHistory(GroupTimeHistory saved, out GroupTimeHistory counterpart)
    {
        counterpart = saved;
        // Partial imports can dissolve the group while leaving one or more edited keys.
        if (!ApplyMixedGroupTimes(saved.Keys.Keys, null, 1, true, saved.CheckGroupCollisions, saved, out var current)) return false;
        var layers = saved.ParentTiming;
        var previous = layers == null ? null : new Dictionary<string, (float Scale, float Shift, TimelineParentClockRates? Rates)>(StringComparer.Ordinal);
        if (layers != null)
            foreach (var group in timelineKeyGroups.Where(group => layers.ContainsKey(group.Id) && group.ParentId != null))
            {
                previous!.Add(group.Id, (group.ParentTimeScale, group.ParentTimeShift, group.ParentClockRates));
                (group.ParentTimeScale, group.ParentTimeShift, group.ParentClockRates) = layers[group.Id];
            }
        counterpart = current! with { ParentTiming = previous };
        return true;
    }

    // Only group-owned times, stretched event speeds and affected Take bounds enter history.
    // Resolve and validate the entire edit before writing to an actor, camera or scene lane.
    private bool ApplyMixedGroupTimes(IEnumerable<string> selection, Func<float, float>? mapTime, float durationFactor,
        bool captureHistory, bool checkGroupCollisions, GroupTimeHistory? restore, out GroupTimeHistory? before,
        string? movingParentId = null)
    {
        before = null;
        var entriesByToken = new Dictionary<string, TimelineKeyTimeEntry>(StringComparer.Ordinal);
        var uniqueEntries = new Dictionary<string, TimelineKeyTimeEntry>(StringComparer.Ordinal);
        foreach (var entry in TimelineKeyTimes(selection.ToHashSet(StringComparer.Ordinal), exactKeys: !checkGroupCollisions))
        {
            string identity = entry.Tokens[0];
            if (uniqueEntries.TryGetValue(identity, out var existing))
            {
                if (existing.Domain != entry.Domain || existing.Time != entry.Time) return false;
                foreach (var token in entry.Tokens) entriesByToken.TryAdd(token, existing);
                continue;
            }
            uniqueEntries.Add(identity, entry);
            foreach (var token in entry.Tokens) entriesByToken.TryAdd(token, entry);
        }

        var selectedByIdentity = new Dictionary<string, TimelineKeyTimeEntry>(StringComparer.Ordinal);
        foreach (var token in selection)
        {
            if (!entriesByToken.TryGetValue(token, out var entry)) return false;
            selectedByIdentity.TryAdd(entry.Tokens[0], entry);
        }
        var selected = selectedByIdentity.Values.ToArray();
        var members = selected.SelectMany(entry => entry.Tokens).ToHashSet(StringComparer.Ordinal);
        if (restore != null && !selectedByIdentity.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(restore.Keys.Keys)) return false;
        var targets = new List<(TimelineKeyTimeEntry Entry, float Time)>(selected.Length);
        var targetTimes = new Dictionary<string, float>(StringComparer.Ordinal);
        var speeds = new Dictionary<string, float>(StringComparer.Ordinal);
        var oldKeys = captureHistory ? new Dictionary<string, GroupKeyTiming>(StringComparer.Ordinal) : null;
        foreach (var entry in selected)
        {
            string token = entry.Tokens[0];
            var saved = restore?.Keys[token];
            if (saved != null && saved.Domain != entry.Domain) return false;
            float stored = saved?.StoredTime ?? mapTime!(entry.Time) * entry.Scale;
            if (!float.IsFinite(stored) || stored < 0) return false;
            float? speed = saved?.Speed;
            if (restore == null && durationFactor != 1 && entry.Speed is { } original) speed = original / durationFactor;
            if (speed is { } nextSpeed)
            {
                if (entry.Speed == null || !float.IsFinite(nextSpeed) || nextSpeed < 0 || nextSpeed > 8) return false;
                speeds.Add(token, nextSpeed);
            }
            targets.Add((entry, stored / entry.Scale));
            targetTimes.Add(token, stored);
            oldKeys?.Add(token, new(entry.Domain, entry.StoredTime, speed.HasValue ? entry.Speed : null));
        }
        if (movingParentId != null && TimelineGroupRangesOverlap(
                targets.Select(target => (target.Entry.Domain, target.Time)), uniqueEntries.Values, movingParentId))
        {
            TimelineParentTimingFailure = ParentTimingFailure.GroupOverlap;
            return false;
        }
        if (checkGroupCollisions)
        {
            foreach (var domainTargets in targets.GroupBy(target => target.Entry.Domain, StringComparer.Ordinal))
            {
                var orderedTargets = domainTargets.OrderBy(target => target.Time).ToArray();
                // Camera motion already supports distinct timestamps on either
                // side of a cut in a camera-only group. Apply the same rule here.
                bool cameraMotion = domainTargets.Key == "camera";
                for (int i = 1; i < orderedTargets.Length; i++)
                {
                    float gap = orderedTargets[i].Time - orderedTargets[i - 1].Time;
                    if (gap <= 0 || (!cameraMotion && gap < .0005f)) return false;
                }
            }

            var orderedEntriesByDomain = uniqueEntries.Values
                .GroupBy(entry => entry.Domain, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.OrderBy(entry => entry.Time).ToArray(), StringComparer.Ordinal);
            foreach (var target in targets)
            {
                var domainEntries = orderedEntriesByDomain[target.Entry.Domain];
                int lower = LowerBound(domainEntries, target.Time - .0005f);
                int upper = LowerBound(domainEntries, target.Time + .0005f);
                for (int i = lower; i < upper; i++)
                    if (!domainEntries[i].Tokens.Any(members.Contains) && Math.Abs(domainEntries[i].Time - target.Time) < .0005f)
                        return false;
            }
        }

        var takeUpdates = new Dictionary<ActorAnimationTimeline, Dictionary<string, ActorBoneTakeRange>>();
        var oldRanges = captureHistory ? new Dictionary<(string?, string), ActorBoneTakeRange>() : null;
        var editedRoots = new List<string?>();
        bool editedBones = false;
        bool PrepareActor(ActorAnimationTimeline timeline, string? actorId)
        {
            var localMembers = actorId == null ? members : TimelineKeyReference.ForActor(members, actorId, false);
            if (localMembers.Any(token => token.StartsWith("root:", StringComparison.Ordinal))) editedRoots.Add(actorId);
            if (!localMembers.Any(token => token.StartsWith("bones:", StringComparison.Ordinal))) return true;
            editedBones = true;
            string Token(string key) => PoseKeyToken(actorId, "bones", key);
            Dictionary<string, ActorBoneTakeRange>? exact = null;
            if (restore != null)
                exact = restore.Ranges.Where(pair => pair.Key.Role == actorId)
                    .ToDictionary(pair => pair.Key.Take, pair => pair.Value, StringComparer.Ordinal);
            if (!TryRetimeRenderedTakes(timeline, localMembers, key => targetTimes[Token(key.Id)],
                    (range, end) => mapTime!(ToDirectorActorAnimationTime(end ? range.EndTime : range.StartTime)) * ActorAnimationPlaybackScale,
                    out var ranges, exact)) return false;
            if (ranges.Count == 0) return true;
            takeUpdates.Add(timeline, ranges);
            if (oldRanges != null)
                foreach (var range in timeline.RenderedBoneTakes)
                    if (ranges.ContainsKey(range.Id)) oldRanges.Add((actorId, range.Id), range);
            return true;
        }

        if (ActorWorkspaceEntries.Count == 0)
        {
            if (!PrepareActor(ActorAnimationTimeline, null)) return false;
        }
        else
            foreach (var actor in ActorWorkspaceEntries)
                if (!PrepareActor(GroupActorTimelines(actor).Animation, actor.Id))
                    return false;

        if (restore != null && !restore.Ranges.Keys.ToHashSet().SetEquals(oldRanges!.Keys)) return false;
        if (oldKeys != null) before = new(oldKeys, oldRanges!, checkGroupCollisions);
        bool movesWorld = targetTimes.Keys.Any(IsWorldTimingKey);
        var worldDraft = movesWorld && ReadSelectedWorldDraftKey() is { } selectedWorld
            ? WorldTimeline.CloneKey(selectedWorld) : null;
        var changedScenes = SetTimelineKeyTimes(targetTimes, speeds);
        foreach (var (timeline, ranges) in takeUpdates) ApplyRenderedTakeRanges(timeline, ranges);
        if (IsActorWorkspaceRecording) RefreshCurrentEditorsFromSelectedWorkspace();
        AfterTimelineBulkEdit(membershipChanged: false);
        foreach (string? role in editedRoots) RefreshEditedRoot(role);
        if (movesWorld)
        {
            // Each channel is sampled in key order, including after a key crosses an unrelated time key.
            WorldTimeline.Keyframes.Sort((left, right) => left.Time.CompareTo(right.Time));
            RefreshWorldKeyDraft(worldDraft);
            RefreshEditedWorldKeys();
            RefreshEditedCameraLanes(targetTimes.Keys.Select(token => token[..token.IndexOf(':')]).Where(IsCameraKeyLane),
                timelineWorldTime);
        }
        if (changedScenes != null) RefreshRetimedSceneObjects(changedScenes, movesWorld ? timelineWorldTime : null);
        if (editedBones)
        {
            BoneDraftHistoryRevision++;
            PublishBonePreview();
        }
        return true;

        static int LowerBound(TimelineKeyTimeEntry[] entries, float time)
        {
            int low = 0;
            int high = entries.Length;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (entries[middle].Time < time) low = middle + 1;
                else high = middle;
            }
            return low;
        }
    }

    private bool TimelineGroupRangesOverlap(IEnumerable<(string Domain, float Time)> incoming,
        IEnumerable<TimelineKeyTimeEntry> existingKeys, string? movingTreeId = null)
    {
        var intervals = incoming.GroupBy(key => key.Domain, StringComparer.Ordinal).ToDictionary(group => group.Key,
            group => (Start: group.Min(key => key.Time), End: group.Max(key => key.Time)), StringComparer.Ordinal);
        foreach (var lane in TimelineGroupLanes(existingKeys, intervals.Keys.ToHashSet(StringComparer.Ordinal), movingTreeId))
        {
            var proposed = intervals[lane.Key];
            if (proposed.Start <= lane.Max(key => key.Time) && proposed.End >= lane.Min(key => key.Time))
                return true;
        }
        return false;
    }

    internal (List<(float Start, float End)> Ranges, HashSet<string> Keys) TimelineGroupSnapGuides(TimelineKeyGroup group)
    {
        var ranges = new List<(float Start, float End)>();
        var snapKeys = new HashSet<string>(StringComparer.Ordinal);
        string treeId = group.ParentId ?? group.Id;
        if (timelineKeyGroups.All(other => (other.ParentId ?? other.Id) == treeId))
            return (ranges, snapKeys);

        var grouped = timelineKeyGroups.SelectMany(other => other.Members).ToHashSet(StringComparer.Ordinal);
        var keys = TimelineKeyTimes(grouped, exactKeys: true).ToArray();
        var selection = group.Members.ToHashSet(StringComparer.Ordinal);
        var domains = keys.Where(key => key.Tokens.Any(selection.Contains)).Select(key => key.Domain)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var lane in TimelineGroupLanes(keys, domains, treeId))
        {
            ranges.Add((lane.Min(key => key.Time), lane.Max(key => key.Time)));
            snapKeys.UnionWith(lane.SelectMany(key => key.Tokens));
        }
        return (ranges, snapKeys);
    }

    private IEnumerable<IGrouping<string, TimelineKeyTimeEntry>> TimelineGroupLanes(
        IEnumerable<TimelineKeyTimeEntry> existingKeys, HashSet<string> domains, string? excludedTree)
    {
        var existing = existingKeys.Where(key => domains.Contains(key.Domain))
            .SelectMany(entry => entry.Tokens.Select(token => (token, entry)))
            .ToLookup(pair => pair.token, pair => pair.entry, StringComparer.Ordinal);
        foreach (var tree in timelineKeyGroups.GroupBy(group => group.ParentId ?? group.Id, StringComparer.Ordinal))
        {
            if (tree.Key == excludedTree) continue;
            var keys = tree.SelectMany(group => group.Members).SelectMany(member => existing[member]);
            foreach (var lane in keys.GroupBy(key => key.Domain, StringComparer.Ordinal)) yield return lane;
        }
    }

    internal bool TryGetTimelineKeyTime(string token, out float time)
    {
        float resolvedTime = 0;
        bool found = false;
        void Check(string lane, string id, float value)
        {
            if (!found && token == TimelineKeyId(lane, id))
            {
                resolvedTime = ToDirectorTrackTime(lane, value);
                found = true;
            }
        }

        foreach (var key in CameraTimeline.Keyframes) Check("camera", key.Id, key.Time);
        foreach (var key in CameraTimeline.LensKeyframes) Check("lens", key.Id, key.Time);
        foreach (var key in CameraTimeline.FovKeyframes) Check("fov", key.Id, key.Time);
        foreach (var key in CameraTimeline.DistanceKeyframes) Check("distance", key.Id, key.Time);
        foreach (var key in CameraTimeline.DofKeyframes) Check("dof", key.Id, key.Time);
        foreach (var key in WorldTimeline.Keyframes) Check("world", key.Id, key.Time);
        if (ActorWorkspaceEntries.Count == 0) CheckActor(ActorTimeline, ActorAnimationTimeline, null, selected: true);
        foreach (var actor in ActorWorkspaceEntries)
        {
            var (root, animation) = GroupActorTimelines(actor);
            CheckActor(root, animation, actor.Id, selected: actor.Id == SelectedActorWorkspaceEntry?.Id);
        }
        foreach (var item in SceneKeyTimes())
            if (item.Id == token) { resolvedTime = item.Time; found = true; }
        time = resolvedTime;
        return found;

        void CheckActor(ActorTimeline root, ActorAnimationTimeline animation, string? actorId, bool selected)
        {
            bool Matches(string lane, string id) => token == TimelineKeyId(lane, id) && selected ||
                actorId != null && token == TimelineKeyReference.Actor(actorId, lane, id);
            if (!selected && actorId != null && !TimelineKeyReference.ForActor([token], actorId, false).Any()) return;
            foreach (var key in root.Keyframes) if (Matches("root", key.Id)) { resolvedTime = ToDirectorActorRootTime(key.Time); found = true; return; }
            foreach (var key in animation.Keyframes) if (Matches("anim", key.Id)) { resolvedTime = ToDirectorActorAnimationTime(key.Time); found = true; return; }
            foreach (var key in animation.LipKeyframes) if (Matches("lip", key.Id)) { resolvedTime = ToDirectorActorAnimationTime(key.Time); found = true; return; }
            foreach (var key in animation.GazeKeyframes) if (Matches("gaze", key.Id)) { resolvedTime = ToDirectorActorAnimationTime(key.Time); found = true; return; }
            foreach (var key in animation.NativeEyeKeyframes) if (Matches("native_eye", key.Id)) { resolvedTime = ToDirectorActorAnimationTime(key.Time); found = true; return; }
            foreach (var key in animation.ParameterKeyframes) if (Matches("params", key.Id)) { resolvedTime = ToDirectorActorAnimationTime(key.Time); found = true; return; }
            foreach (var key in animation.RaceKeyframes) if (Matches("race", key.Id)) { resolvedTime = ToDirectorActorAnimationTime(key.Time); found = true; return; }
            foreach (var track in animation.BoneTracks)
                foreach (var key in track.Keyframes)
                    if (Matches("bones", key.Id)) { resolvedTime = ToDirectorActorAnimationTime(key.Time); found = true; return; }
            foreach (var key in animation.VfxEvents) if (Matches("vfx", key.Id)) { resolvedTime = ToDirectorActorAnimationTime(key.Time); found = true; return; }
        }
    }

    internal Dictionary<string, float> TimelineKeyTimeIndex() => CollectTimelineKeyTimes(null);

    internal Dictionary<string, float> CollectTimelineKeyTimes(HashSet<string>? requested)
    {
        var result = new Dictionary<string, float>(StringComparer.Ordinal);
        if (requested is { Count: 0 }) return result;
        foreach (var entry in TimelineKeyTimes(requested, exactKeys: true))
            foreach (var token in entry.Tokens)
                if (requested == null || requested.Contains(token)) result.TryAdd(token, entry.Time);
        return result;
    }

    private (ActorTimeline Root, ActorAnimationTimeline Animation) GroupActorTimelines(TimelineActorEntity actor) =>
        actor.Id == SelectedActorWorkspaceEntry?.Id && !IsActorWorkspaceRecording
            ? (ActorTimeline, ActorAnimationTimeline) : (actor.RootTimeline, actor.AnimationTimeline);

    private IEnumerable<TimelineKeyTimeEntry> TimelineKeyTimes(HashSet<string>? scope = null, bool exactKeys = false)
    {
        static ILookup<string, string>? Lanes(HashSet<string>? tokens) =>
            tokens?.Where(token => token.IndexOf(':') > 0)
                .ToLookup(token => token[..token.IndexOf(':')], token => token[(token.IndexOf(':') + 1)..], StringComparer.Ordinal);

        IEnumerable<T> InLane<T>(ILookup<string, string>? lanes, string lane, List<T> keys, Func<T, string> id, string? owner = null)
        {
            if (lanes == null) return keys;
            if (!lanes.Contains(lane)) return Array.Empty<T>();
            var members = lanes[lane];
            if (owner != null)
            {
                string prefix = owner + ":";
                members = members.Where(token => token.StartsWith(prefix, StringComparison.Ordinal)).Select(token => token[prefix.Length..]);
                if (!members.Any()) return Array.Empty<T>();
            }
            if (!exactKeys) return keys;
            var ids = members.ToHashSet(StringComparer.Ordinal);
            return keys.Where(key => ids.Contains(id(key)));
        }

        var global = Lanes(scope);
        foreach (var key in InLane(global, "camera", CameraTimeline.Keyframes, static k => k.Id)) yield return Entry("camera", key.Id, "camera", key.Time, CameraPlaybackScale);
        foreach (var key in InLane(global, "lens", CameraTimeline.LensKeyframes, static k => k.Id)) yield return Entry("lens", key.Id, "lens", key.Time, CameraPlaybackScale);
        foreach (var key in InLane(global, "fov", CameraTimeline.FovKeyframes, static k => k.Id)) yield return Entry("fov", key.Id, "fov", key.Time, CameraPlaybackScale);
        foreach (var key in InLane(global, "distance", CameraTimeline.DistanceKeyframes, static k => k.Id)) yield return Entry("distance", key.Id, "distance", key.Time, CameraPlaybackScale);
        foreach (var key in InLane(global, "dof", CameraTimeline.DofKeyframes, static k => k.Id)) yield return Entry("dof", key.Id, "dof", key.Time, CameraPlaybackScale);
        foreach (var key in InLane(global, "world", WorldTimeline.Keyframes, static k => k.Id)) yield return Entry("world", key.Id, "world", key.Time);

        if (ActorWorkspaceEntries.Count == 0)
        {
            foreach (var entry in ActorKeys(ActorTimeline, ActorAnimationTimeline, null, includeLegacy: true)) yield return entry;
        }
        else
        {
            foreach (var actor in ActorWorkspaceEntries)
            {
                bool selected = actor.Id == SelectedActorWorkspaceEntry?.Id;
                var (root, animation) = GroupActorTimelines(actor);
                foreach (var entry in ActorKeys(root, animation, actor.Id, includeLegacy: selected)) yield return entry;
            }
        }

        foreach (var item in sceneObjects)
        {
            foreach (var key in InLane(global, "scene-transform", item.Keys, static k => k.Id, item.Id))
                yield return new([SceneKeyToken(item.Id, "scene-transform", key.Id)], $"scene:{item.Id}:transform", key.Time);
            foreach (var key in InLane(global, "scene-cue", item.Cues, static k => k.Id, item.Id))
                yield return new([SceneKeyToken(item.Id, "scene-cue", key.Id)], $"scene:{item.Id}:cue", key.Time);
            if (item.PartTracks is { } parts)
                foreach (var (partId, keys) in parts)
                    foreach (var key in InLane(global, ScenePartLane, keys, static key => key.Id, item.Id))
                        yield return new([SceneKeyToken(item.Id, ScenePartLane, key.Id)], $"scene:{item.Id}:part:{partId}", key.Time);
        }

        static TimelineKeyTimeEntry Entry(string lane, string id, string domain, float storedTime, float scale = 1) =>
            new([TimelineKeyId(lane, id)], domain, storedTime, scale);

        IEnumerable<TimelineKeyTimeEntry> ActorKeys(ActorTimeline root, ActorAnimationTimeline animation,
            string? actorId, bool includeLegacy)
        {
            var local = actorId == null || scope == null ? scope : TimelineKeyReference.ForActor(scope, actorId, includeLegacy);
            if (local is { Count: 0 }) yield break;
            var byLane = Lanes(local);
            string[] Tokens(string lane, string id) => actorId == null
                ? [TimelineKeyId(lane, id)]
                : includeLegacy ? [TimelineKeyReference.Actor(actorId, lane, id), TimelineKeyId(lane, id)]
                : [TimelineKeyReference.Actor(actorId, lane, id)];
            TimelineKeyTimeEntry ActorEntry(string lane, string id, float storedTime, string? detail = null, float? speed = null) =>
                new(Tokens(lane, id), $"actor:{actorId}:{lane}:{detail}", storedTime,
                    lane == "root" ? ActorRootPlaybackScale : ActorAnimationPlaybackScale, speed);
            foreach (var key in InLane(byLane, "root", root.Keyframes, static k => k.Id)) yield return ActorEntry("root", key.Id, key.Time);
            foreach (var key in InLane(byLane, "anim", animation.Keyframes, static k => k.Id)) yield return ActorEntry("anim", key.Id, key.Time, ClipboardAnimationLane(key), key.Speed);
            foreach (var key in InLane(byLane, "lip", animation.LipKeyframes, static k => k.Id)) yield return ActorEntry("lip", key.Id, key.Time, speed: key.Speed);
            foreach (var key in InLane(byLane, "gaze", animation.GazeKeyframes, static k => k.Id)) yield return ActorEntry("gaze", key.Id, key.Time, "gaze:" + key.Channel);
            foreach (var key in InLane(byLane, "native_eye", animation.NativeEyeKeyframes, static k => k.Id)) yield return ActorEntry("native_eye", key.Id, key.Time);
            foreach (var key in InLane(byLane, "params", animation.ParameterKeyframes, static k => k.Id)) yield return ActorEntry("params", key.Id, key.Time, "params:" + key.Channel);
            foreach (var key in InLane(byLane, "race", animation.RaceKeyframes, static k => k.Id)) yield return ActorEntry("race", key.Id, key.Time);
            if (byLane == null || byLane.Contains("bones"))
            {
                var ids = exactKeys && byLane != null ? byLane["bones"].ToHashSet(StringComparer.Ordinal) : null;
                foreach (var track in animation.BoneTracks)
                    foreach (var key in track.Keyframes)
                        if (ids == null || ids.Contains(key.Id))
                            yield return ActorEntry("bones", key.Id, key.Time, ClipboardBoneLane(track.Bone, track.RenderedCapture));
            }
            foreach (var key in InLane(byLane, "vfx", animation.VfxEvents, static k => k.Id)) yield return ActorEntry("vfx", key.Id, key.Time);
        }
    }

    private List<SceneObjectEntry>? SetTimelineKeyTimes(IReadOnlyDictionary<string, float> storedTimes,
        IReadOnlyDictionary<string, float> speeds)
    {
        foreach (var key in CameraTimeline.Keyframes)
            if (TryGetTime("camera", key.Id, null, out float time)) key.Time = time;
        foreach (var key in CameraTimeline.LensKeyframes)
            if (TryGetTime("lens", key.Id, null, out float time)) key.Time = time;
        foreach (var key in CameraTimeline.FovKeyframes)
            if (TryGetTime("fov", key.Id, null, out float time)) key.Time = time;
        foreach (var key in CameraTimeline.DistanceKeyframes)
            if (TryGetTime("distance", key.Id, null, out float time)) key.Time = time;
        foreach (var key in CameraTimeline.DofKeyframes)
            if (TryGetTime("dof", key.Id, null, out float time)) key.Time = time;
        foreach (var key in WorldTimeline.Keyframes)
            if (TryGetTime("world", key.Id, null, out float time)) key.Time = time;
        foreach (var entry in ActorWorkspaceEntries)
        {
            var (root, animation) = GroupActorTimelines(entry);
            SetActor(root, animation, entry.Id);
        }
        if (ActorWorkspaceEntries.Count == 0) SetActor(ActorTimeline, ActorAnimationTimeline, null);
        return storedTimes.Keys.Any(IsSceneTimingKey)
            ? EditSceneKeyTimes((token, _) => storedTimes.TryGetValue(token, out float time) ? time : null) : null;

        void SetActor(ActorTimeline rootTimeline, ActorAnimationTimeline animationTimeline, string? actorId)
        {
            foreach (var key in rootTimeline.Keyframes)
                if (TryGetTime("root", key.Id, actorId, out float time)) key.Time = time;
            foreach (var key in animationTimeline.Keyframes)
            {
                string token = PoseKeyToken(actorId, "anim", key.Id);
                if (storedTimes.TryGetValue(token, out float time)) key.Time = time;
                if (speeds.TryGetValue(token, out float speed)) key.Speed = speed;
            }
            foreach (var key in animationTimeline.LipKeyframes)
            {
                string token = PoseKeyToken(actorId, "lip", key.Id);
                if (storedTimes.TryGetValue(token, out float time)) key.Time = time;
                if (speeds.TryGetValue(token, out float speed)) key.Speed = speed;
            }
            foreach (var key in animationTimeline.GazeKeyframes)
                if (TryGetTime("gaze", key.Id, actorId, out float time)) key.Time = time;
            foreach (var key in animationTimeline.NativeEyeKeyframes)
                if (TryGetTime("native_eye", key.Id, actorId, out float time)) key.Time = time;
            foreach (var key in animationTimeline.ParameterKeyframes)
                if (TryGetTime("params", key.Id, actorId, out float time)) key.Time = time;
            foreach (var key in animationTimeline.RaceKeyframes)
                if (TryGetTime("race", key.Id, actorId, out float time)) key.Time = time;
            foreach (var track in animationTimeline.BoneTracks)
            {
                bool changed = false;
                for (int i = 0; i < track.Keyframes.Count; i++)
                    if (TryGetTime("bones", track.Keyframes[i].Id, actorId, out float time))
                    {
                        track.Keyframes[i] = track.Keyframes[i] with { Time = time };
                        changed = true;
                    }
                if (changed) track.InvalidateSampleIndex();
            }
            foreach (var key in animationTimeline.VfxEvents)
                if (TryGetTime("vfx", key.Id, actorId, out float time)) key.Time = time;
        }

        bool TryGetTime(string lane, string id, string? actorId, out float time)
        {
            return storedTimes.TryGetValue(actorId == null ? TimelineKeyId(lane, id) :
                TimelineKeyReference.Actor(actorId, lane, id), out time);
        }
    }
}
