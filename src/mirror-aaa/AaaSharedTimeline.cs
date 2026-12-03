#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

public sealed record AaaSharedTrack(string Key, JsonElement Payload);
public sealed record AaaTrackResult(string Key, long Revision, bool Applied, IReadOnlyList<Guid> MissingRoles);

public sealed class AaaSharedTimeline(SceneProjectFile project)
{
    private const string Prefix = "timeline:";
    private const string ActorPrefix = Prefix + "actor:";
    private const string CameraKey = CameraKeyframeDelta.Key;
    private const string WorldKey = Prefix + "world";
    private const string DirectorKey = Prefix + "director";
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    private readonly Dictionary<string, Installed> installed = new(StringComparer.Ordinal);
    private Dictionary<Guid, MirrorLocalRole> previousRoles = [];
    private Dictionary<int, SceneActorSlot> previousSlots = [];
    private long confirmedRevision = -1;

    private sealed record CameraTrack(CameraTimeline Track, Dictionary<string, Guid>? Follows,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? Layout = null);
    private sealed record AnimationTrack(ActorAnimationTimeline Track, Dictionary<int, Guid>? GazeTargets);
    private sealed record Update(AaaTrackResult Result, Func<Action>? Apply);
    private sealed record Installed(AaaTrackResult Result, Action Restore);

    public static AaaSharedTrack Camera(CameraTimeline timeline, IReadOnlyDictionary<string, Guid> follows) =>
        Camera(timeline, follows, null);

    internal static AaaSharedTrack Camera(CameraTimeline timeline, IReadOnlyDictionary<string, Guid> follows, string? layout)
    {
        var track = Copy(timeline);
        foreach (var key in track.Keyframes) key.FollowActorBinding = null;
        return Encode(CameraKey, new CameraTrack(track, new(follows, StringComparer.Ordinal), layout));
    }

    public static AaaSharedTrack World(WorldTimeline timeline) => Encode(WorldKey, timeline);
    public static AaaSharedTrack Director(SceneDirectorSettings settings) => Encode(DirectorKey, settings);

    public static AaaSharedTrack ActorRoot(Guid role, ActorTimeline timeline)
    {
        var track = Copy(timeline);
        track.Binding = new ActorBinding();
        return Encode(ActorKey(role, "root"), track);
    }

    public static AaaSharedTrack ActorAnimation(Guid role, ActorAnimationTimeline timeline,
        IReadOnlyDictionary<int, Guid> gazeTargets)
    {
        var track = Copy(timeline);
        track.Binding = new ActorBinding();
        foreach (var key in track.GazeKeyframes) key.NativeTargetId = 0;
        return Encode(ActorKey(role, "animation"), new AnimationTrack(track, new(gazeTargets)));
    }

    public IReadOnlyList<AaaTrackResult> Apply(MirrorReplicaView view, IReadOnlyDictionary<Guid, MirrorLocalRole> localRoles)
    {
        if (view.Revision is not { } revision || revision < confirmedRevision)
            throw Invalid("Expected confirmed timeline revisions in order.");
        if (localRoles.Values.Any(role => role.Slot <= 0) ||
            localRoles.Values.Select(role => role.Slot).Distinct().Count() != localRoles.Count)
            throw Invalid("Local timeline slots must be unique.");

        var slots = project.Actors.ToDictionary(actor => actor.ActorSlot);
        bool bindingsChanged = localRoles.Count != previousRoles.Count || slots.Count != previousSlots.Count ||
            localRoles.Any(role => !previousRoles.TryGetValue(role.Key, out var prior) || prior != role.Value) ||
            slots.Any(slot => !previousSlots.TryGetValue(slot.Key, out var prior) || !ReferenceEquals(prior, slot.Value));
        var updates = new List<Update>();
        var retained = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in view.Project)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            if (!view.ProjectRevisions.TryGetValue(key, out var next) || next <= 0 || next > revision)
                throw Invalid("Shared track has no confirmed revision.");
            if ((!bindingsChanged || key is WorldKey or DirectorKey) &&
                installed.TryGetValue(key, out var existing) && existing.Result.Revision == next)
            {
                retained.Add(key);
                updates.Add(new(existing.Result, null));
                continue;
            }
            var data = MirrorTimelinePayload.Unpack(value);
            var update = key switch
            {
                CameraKey => PrepareCamera(key, next, Read<CameraTrack>(data), localRoles),
                WorldKey => PrepareWorld(key, next, Read<WorldTimeline>(data)),
                DirectorKey => PrepareDirector(key, next, Read<SceneDirectorSettings>(data)),
                _ when key.StartsWith(ActorPrefix, StringComparison.Ordinal) => PrepareActor(key, next, data, localRoles, slots),
                _ => throw Invalid("Unknown shared timeline track.")
            };
            updates.Add(update);
        }

        // Validate every requested track before touching any local archive data.
        foreach (string key in installed.Keys.Where(key => !retained.Contains(key)).ToArray())
        {
            installed[key].Restore();
            installed.Remove(key);
        }
        foreach (var update in updates)
            if (update.Apply is { } install)
                installed.Add(update.Result.Key, new Installed(update.Result, install()));
        previousRoles = new(localRoles);
        previousSlots = slots;
        confirmedRevision = revision;
        return updates.Select(update => update.Result).ToArray();
    }

    internal void Restore()
    {
        foreach (var track in installed.Values) track.Restore();
        installed.Clear();
    }

    internal static MirrorReplicaView KeepConfirmedTracks(MirrorReplicaView accepted, MirrorReplicaView current)
    {
        var project = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, value) in accepted.Project)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal) || !current.Project.ContainsKey(key)) continue;
            if (TryActorTrack(key, out var role, out _) &&
                (!accepted.Actors.TryGetValue(role, out var previous) || !current.Actors.TryGetValue(role, out var live) ||
                 previous.Profile.GrantId != live.Profile.GrantId || previous.Profile.OwnerId != live.Profile.OwnerId))
                continue;
            project.Add(key, value);
            revisions.Add(key, accepted.ProjectRevisions[key]);
        }
        return current with { Project = project, ProjectRevisions = revisions };
    }

    private Update PrepareCamera(string key, long revision, CameraTrack data, IReadOnlyDictionary<Guid, MirrorLocalRole> roles)
    {
        var (track, links, missing) = ResolveCamera(data, roles);
        return new(Ready(key, revision, missing), () =>
        {
            var replaceTrack = Replace(() => project.Camera, value => project.Camera = value, track);
            var replaceLinks = Replace(() => project.CameraActorLinks, value => project.CameraActorLinks = value, links);
            return () => { replaceTrack(); replaceLinks(); };
        });
    }

    internal static CameraTimeline ReadRoomCamera(JsonElement payload, string layout, IReadOnlyDictionary<Guid, MirrorLocalRole> roles)
    {
        var data = Read<CameraTrack>(MirrorTimelinePayload.Unpack(payload));
        if (data.Layout != layout) throw Invalid("The camera belongs to a different map layout.");
        if (data.Track?.Keyframes?.Any(frame => frame != null && frame.FollowActorRoot &&
            (string.IsNullOrWhiteSpace(frame.Id) ||
                data.Follows?.TryGetValue(frame.Id, out var target) != true || target == Guid.Empty)) == true)
            throw Invalid("The camera has an incomplete actor binding.");
        var (track, _, missing) = ResolveCamera(data, roles);
        if (missing.Count != 0) throw Invalid("A camera follows an actor that is not bound locally.");
        return track;
    }

    private static (CameraTimeline Track, List<SceneCameraActorLink> Links, HashSet<Guid> Missing)
        ResolveCamera(CameraTrack data, IReadOnlyDictionary<Guid, MirrorLocalRole> roles)
    {
        var track = data.Track ?? throw Invalid("Missing camera track.");
        RequireKeys(track.Keyframes, item => item.Id);
        RequireKeys(track.LensKeyframes, item => item.Id);
        RequireKeys(track.FovKeyframes, item => item.Id);
        RequireKeys(track.DistanceKeyframes, item => item.Id);
        RequireKeys(track.DofKeyframes, item => item.Id);
        TimelineIo.NormalizeCamera(track);
        track.Duration = TimelineMath.CameraDuration(track);
        var links = new List<SceneCameraActorLink>();
        var missing = new HashSet<Guid>();
        foreach (var camera in track.Keyframes)
        {
            camera.FollowActorBinding = null;
            if (!camera.FollowActorRoot) continue;
            if (data.Follows?.TryGetValue(camera.Id, out var role) == true && role != Guid.Empty)
            {
                if (roles.TryGetValue(role, out var local))
                {
                    camera.FollowActorBinding = Binding(local);
                    links.Add(new SceneCameraActorLink { CameraKeyframeId = camera.Id, ActorSlot = local.Slot });
                    continue;
                }
                missing.Add(role);
            }
            camera.FollowActorRoot = false;
        }
        return (track, links, missing);
    }

    private Update PrepareWorld(string key, long revision, WorldTimeline track)
    {
        RequireKeys(track.Keyframes, item => item.Id);
        track.Normalize();
        return new(Ready(key, revision, []), () => Replace(() => project.World, value => project.World = value, track));
    }

    private Update PrepareDirector(string key, long revision, SceneDirectorSettings settings)
    {
        float[] speeds = [settings.PlaybackSpeed, settings.CameraPlaybackSpeed,
            settings.ActorRootPlaybackSpeed, settings.ActorAnimationPlaybackSpeed];
        if (!float.IsFinite(settings.CurrentTime) || settings.CurrentTime < 0 ||
            speeds.Any(speed => !float.IsFinite(speed) || speed is < 0.05f or > 4) ||
            !float.IsFinite(settings.CameraBreathingSpeed) || !float.IsFinite(settings.CameraBreathingStrength))
            throw Invalid("Invalid shared director settings.");
        return new(Ready(key, revision, []), () => Replace(() => project.Director, value => project.Director = value, settings));
    }

    internal static (ActorTimeline? Root, ActorAnimationTimeline? Animation) ReadActorTracks(
        Guid role, MirrorReplicaView view, IReadOnlyDictionary<Guid, MirrorLocalRole> roles)
    {
        if (!roles.TryGetValue(role, out var local)) return default;
        var slot = new SceneActorSlot { ActorSlot = local.Slot };
        var slots = new Dictionary<int, SceneActorSlot> { [local.Slot] = slot };
        bool root = Apply("root");
        bool animation = Apply("animation");
        return (root ? slot.RootTimeline : null, animation ? slot.AnimationTimeline : null);

        bool Apply(string lane)
        {
            string key = ActorKey(role, lane);
            if (!view.Project.TryGetValue(key, out var payload) ||
                !view.ProjectRevisions.TryGetValue(key, out long revision)) return false;
            var update = PrepareActor(key, revision, MirrorTimelinePayload.Unpack(payload), roles, slots);
            if (update.Apply is not { } install) return false;
            install();
            return true;
        }
    }

    private static Update PrepareActor(string key, long revision, JsonElement value,
        IReadOnlyDictionary<Guid, MirrorLocalRole> roles, Dictionary<int, SceneActorSlot> slots)
    {
        if (!TryActorTrack(key, out var role, out var lane))
            throw Invalid("Invalid shared actor track key.");
        var local = roles.GetValueOrDefault(role);
        var actor = local == null ? null : slots.GetValueOrDefault(local.Slot);

        if (lane == "root")
        {
            var track = Read<ActorTimeline>(value);
            RequireKeys(track.Keyframes, item => item.Id);
            TimelineIo.NormalizeActor(track);
            if (actor == null || local == null) return Pending();
            track.Binding = Binding(local);
            track.Duration = TimelineMath.ActorDuration(track);
            return new(Ready(key, revision, []), () => Replace(() => actor.RootTimeline, value => actor.RootTimeline = value, track));
        }

        var data = Read<AnimationTrack>(value);
        var animation = data.Track ?? throw Invalid("Missing actor animation track.");
        RequireKeys(animation.Keyframes, item => item.Id);
        RequireKeys(animation.LipKeyframes, item => item.Id);
        RequireKeys(animation.GazeKeyframes, item => item.Id);
        RequireKeys(animation.NativeEyeKeyframes, item => item.Id);
        RequireKeys(animation.ParameterKeyframes, item => item.Id);
        RequireKeys(animation.RaceKeyframes, item => item.Id);
        RequireKeys(animation.VfxEvents, item => item.Id);
        if (animation.VfxEvents.Any(item => !AaaMirrorPayloads.IsVfxResource(item.ResourcePath)))
            throw Invalid("Invalid actor VFX resource key.");
        TimelineIo.NormalizeActorAnimation(animation);
        if (actor == null || local == null) return Pending();
        animation.Binding = Binding(local);
        animation.Duration = TimelineMath.ActorAnimationDuration(animation);
        var missing = new HashSet<Guid>();
        foreach (var gaze in animation.GazeKeyframes)
        {
            var sourceSlot = gaze.TargetActorSlot;
            gaze.NativeTargetId = 0;
            gaze.TargetActorSlot = 0;
            if (gaze.NativeMode != 1) continue;
            if (data.GazeTargets?.TryGetValue(sourceSlot, out var targetRole) == true && targetRole != Guid.Empty)
            {
                if (roles.TryGetValue(targetRole, out var target) && target.LookAtId != 0)
                {
                    gaze.TargetActorSlot = target.Slot;
                    gaze.NativeTargetId = target.LookAtId;
                    continue;
                }
                missing.Add(targetRole);
            }
            gaze.Enabled = false;
        }
        return new(Ready(key, revision, missing), () =>
            Replace(() => actor.AnimationTimeline, value => actor.AnimationTimeline = value, animation));

        Update Pending() => new(new AaaTrackResult(key, revision, false, [role]), null);
    }

    private static Action Replace<T>(Func<T> read, Action<T> write, T next) where T : class
    {
        T original = read();
        write(next);
        return () => { if (ReferenceEquals(read(), next)) write(original); };
    }

    private static ActorBinding Binding(MirrorLocalRole local) =>
        new()
        {
            Source = (ActorBindingSource)local.Binding.Source, Name = local.Binding.Name,
            ObjectKind = local.Binding.ObjectKind, GameObjectId = local.Binding.GameObjectId,
            EntityId = local.Binding.EntityId, DataId = local.Binding.DataId, ObjectIndex = local.Binding.ObjectIndex
        };

    private static AaaTrackResult Ready(string key, long revision, IEnumerable<Guid> missing) =>
        new(key, revision, true, Array.AsReadOnly(missing.ToArray()));

    private static void RequireKeys<T>(IEnumerable<T>? keys, Func<T, string> id) where T : class
    {
        if (keys is null) throw Invalid("Missing shared timeline keys.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in keys)
            if (item is null || string.IsNullOrWhiteSpace(id(item)) || !seen.Add(id(item)))
                throw Invalid("Shared timeline keys need stable, unique IDs.");
    }

    internal static string ActorKey(Guid role, string track)
    {
        if (role == Guid.Empty) throw new ArgumentException("Expected a shared role ID.", nameof(role));
        return ActorPrefix + role.ToString("N") + ":" + track;
    }

    internal static bool IsActorTrack(string key)
    {
        if (key is CameraKey or WorldKey or DirectorKey) return false;
        if (TryActorTrack(key, out _, out _)) return true;
        throw new ArgumentException("Expected a shared AAA timeline track.", nameof(key));
    }

    private static bool TryActorTrack(string key, out Guid role, out string lane)
    {
        role = Guid.Empty;
        lane = "";
        if (!key.StartsWith(ActorPrefix, StringComparison.Ordinal)) return false;
        string[] parts = key.Split(':');
        if (parts.Length != 4 || !Guid.TryParseExact(parts[2], "N", out role) ||
            role == Guid.Empty || parts[3] is not ("root" or "animation"))
            return false;
        lane = parts[3];
        return true;
    }

    private static AaaSharedTrack Encode<T>(string key, T data) => new(key, JsonSerializer.SerializeToElement(data, Json));
    private static T Copy<T>(T data) where T : class => Read<T>(JsonSerializer.SerializeToElement(data, Json));
    private static T Read<T>(JsonElement data) where T : class => data.Deserialize<T>(Json) ?? throw Invalid("Missing shared track.");
    private static InvalidDataException Invalid(string message) => new(message);
}
