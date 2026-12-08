using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TimelineRecorder.Mirror.V3;

public sealed record MirrorLocalBinding(int Source, string Name, string ObjectKind, ulong GameObjectId,
    uint EntityId, uint DataId, ushort ObjectIndex);

public sealed record MirrorLocalRole(int Slot, string WorkspaceActorId, MirrorLocalBinding Binding, ulong LookAtId);
public sealed class MirrorLocalAudio
{
    private MirrorLocalAudio(string sha256, string filePath)
    {
        Sha256 = sha256;
        FilePath = filePath;
    }

    public string Sha256 { get; }
    public string FilePath { get; }

    public static async Task<MirrorLocalAudio> SelectAsync(string filePath, CancellationToken cancellation = default)
    {
        if (!Path.IsPathFullyQualified(filePath) || Path.GetExtension(filePath).ToLowerInvariant() is not (".wav" or ".mp3"))
            throw new ArgumentException("Select a full local path to a WAV or MP3 file.", nameof(filePath));
        await using var stream = File.OpenRead(filePath);
        return new MirrorLocalAudio(Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation)), filePath);
    }
}
public sealed record MirrorWorkspacePreparation(ReadOnlyMemory<byte>? Content, IReadOnlyList<Guid> MissingRoles,
    bool AudioPending, string? LayoutId);

public static class MirrorWorkspacePortability
{
    private const string ShareKey = "AaaMirrorShare";
    private sealed record Share(int Version, Dictionary<int, Guid> Roles, Audio? Audio, string? LayoutId);
    private sealed record Audio(string? Sha256, float StartTime, float Volume);

    public static byte[] Export(ReadOnlyMemory<byte> archive, MirrorWorkspaceKind kind,
        IReadOnlyDictionary<int, Guid> roles, string? audioSha256 = null, string? layoutId = null)
    {
        var root = Parse(archive, kind);
        var declared = IndexRoles(root, kind);
        if (roles.Count != declared.Count || declared.Keys.Any(slot => !roles.ContainsKey(slot)) ||
            roles.Values.Any(id => id == Guid.Empty) || roles.Values.Distinct().Count() != roles.Count)
            throw new ArgumentException("Supply a distinct stable ID for each archived role slot.", nameof(roles));
        if (audioSha256 is not null && !IsHash(audioSha256))
            throw new ArgumentException("Expected the SHA-256 of the source audio.", nameof(audioSha256));

        Audio? audio = null;
        if (kind == MirrorWorkspaceKind.Scene && root["AudioReference"] is JsonObject reference)
        {
            audio = new Audio(audioSha256?.ToUpperInvariant(), ReadFloat(reference["StartTime"], 0, 86400),
                ReadFloat(reference["Volume"], 1, 1));
            root["AudioReference"] = null;
        }
        foreach (var slots in declared.Values)
            foreach (var entry in slots)
                ScrubActor(entry);
        foreach (var camera in CameraKeys(root)) camera["FollowActorBinding"] = null;
        foreach (var item in Objects(root["SceneObjects"]))
        {
            ScrubObjectActor(item, "Caster");
            ScrubObjectActor(item, "Target");
        }
        // Archive tokens with a logical slot are portable. Old raw runtime tokens
        // do not identify any declared role and must not leave the publisher.
        foreach (var group in Objects(root["KeyGroups"]))
            if (group["Members"] is JsonArray members)
                for (int i = members.Count - 1; i >= 0; i--)
                    if (String(members[i])?.StartsWith("actor:", StringComparison.Ordinal) == true)
                        members.RemoveAt(i);
        root[ShareKey] = JsonSerializer.SerializeToNode(new Share(1, new(roles), audio, layoutId));
        return Serialize(root);
    }

    public static MirrorWorkspacePreparation Prepare(MirrorWorkspace shared,
        IReadOnlyDictionary<Guid, MirrorLocalRole> localRoles, MirrorLocalAudio? localAudio = null)
    {
        var root = Parse(shared.Content, shared.Kind);
        var declared = IndexRoles(root, shared.Kind);
        var share = root[ShareKey]?.Deserialize<Share>() ?? throw Invalid("Missing portable workspace metadata.");
        if (share.Version != 1 || share.Roles is null || share.Roles.Count != declared.Count ||
            share.Roles.Keys.Any(slot => !declared.ContainsKey(slot)) || share.Roles.Values.Any(id => id == Guid.Empty) ||
            share.Roles.Values.Distinct().Count() != share.Roles.Count)
            throw Invalid("Invalid portable role table.");

        var missing = share.Roles.Values.Where(id => !localRoles.ContainsKey(id)).ToArray();
        bool audioPending = share.Audio is not null && !CanBindAudio(share.Audio, localAudio);
        if (missing.Length != 0) return new(null, Array.AsReadOnly(missing), audioPending, share.LayoutId);

        var targets = share.Roles.ToDictionary(entry => entry.Key, entry => localRoles[entry.Value]);
        if (targets.Values.Any(role => role.Slot <= 0 || string.IsNullOrWhiteSpace(role.WorkspaceActorId) || role.Binding is null) ||
            targets.Values.Select(role => role.Slot).Distinct().Count() != targets.Count ||
            targets.Values.Select(role => role.WorkspaceActorId).Distinct(StringComparer.Ordinal).Count() != targets.Count)
            throw new ArgumentException("Local role slots and workspace actor IDs must be unique.", nameof(localRoles));

        foreach (var (slot, entries) in declared)
            foreach (var entry in entries)
                RestoreActor(entry, targets[slot], targets);
        var cameraTargets = new Dictionary<string, MirrorLocalRole>(StringComparer.Ordinal);
        foreach (var link in Objects(root["CameraActorLinks"]))
        {
            var target = Pick(targets, link["ActorSlot"]);
            link["ActorSlot"] = target?.Slot ?? 0;
            if (target != null && String(link["CameraKeyframeId"]) is { } id)
                cameraTargets.TryAdd(id, target);
        }
        foreach (var camera in CameraKeys(root))
        {
            var id = String(camera["Id"]);
            if (id != null && cameraTargets.TryGetValue(id, out var target))
                camera["FollowActorBinding"] = JsonSerializer.SerializeToNode(target.Binding);
            else
            {
                camera["FollowActorBinding"] = null;
                if (camera["FollowActorRoot"] is not null) camera["FollowActorRoot"] = false;
            }
        }
        foreach (var item in Objects(root["SceneObjects"]))
        {
            RestoreObjectActor(item, "Caster", targets);
            RestoreObjectActor(item, "Target", targets);
        }
        foreach (var group in Objects(root["KeyGroups"]))
            if (group["Members"] is JsonArray members)
                RewriteGroupMembers(members, targets);

        if (shared.Kind == MirrorWorkspaceKind.Scene)
            root["AudioReference"] = share.Audio is { } audio && !audioPending
                ? new JsonObject
                {
                    ["FilePath"] = localAudio!.FilePath,
                    ["StartTime"] = Math.Clamp(audio.StartTime, 0, 86400),
                    ["Volume"] = Math.Clamp(audio.Volume, 0, 1)
                }
                : null;
        root.Remove(ShareKey);
        return new(Serialize(root), Array.Empty<Guid>(), audioPending, share.LayoutId);
    }

    private static Dictionary<int, List<JsonObject>> IndexRoles(JsonObject root, MirrorWorkspaceKind kind)
    {
        Dictionary<int, List<JsonObject>> table = [];
        var actors = kind == MirrorWorkspaceKind.Scene ? Objects(root["Actors"]) : new[] { (JsonObject)root["Actor"]! };
        foreach (var actor in actors)
        {
            int slot = Slot(actor["ActorSlot"]);
            if (slot == 0 || !table.TryAdd(slot, [actor])) throw Invalid("Invalid or duplicate actor slot.");
        }
        if (kind == MirrorWorkspaceKind.Actor)
            foreach (var target in Objects(root["GazeTargets"]))
            {
                int slot = Slot(target["ActorSlot"]);
                if (slot == 0) throw Invalid("Invalid gaze target slot.");
                if (!table.TryGetValue(slot, out var entries)) table.Add(slot, entries = []);
                entries.Add(target);
            }
        return table;
    }

    private static void ScrubActor(JsonObject entry)
    {
        entry.Remove("MirrorAssignment");
        entry["SavedBindingMetadata"] = new JsonObject();
        if (entry["RootTimeline"] is JsonObject root) root["Binding"] = new JsonObject();
        if (entry["AnimationTimeline"] is not JsonObject animation) return;
        animation["Binding"] = new JsonObject();
        foreach (var gaze in Objects(animation["GazeKeyframes"])) gaze["NativeTargetId"] = 0;
    }

    private static void RestoreActor(JsonObject entry, MirrorLocalRole self, Dictionary<int, MirrorLocalRole> targets)
    {
        ScrubActor(entry);
        entry["ActorSlot"] = self.Slot;
        entry["SavedBindingMetadata"] = JsonSerializer.SerializeToNode(self.Binding);
        if (entry["RootTimeline"] is JsonObject root) root["Binding"] = JsonSerializer.SerializeToNode(self.Binding);
        if (entry["AnimationTimeline"] is not JsonObject animation) return;
        animation["Binding"] = JsonSerializer.SerializeToNode(self.Binding);
        foreach (var gaze in Objects(animation["GazeKeyframes"]))
        {
            var target = Pick(targets, gaze["TargetActorSlot"]);
            gaze["TargetActorSlot"] = target?.Slot ?? 0;
            if (Slot(gaze["NativeMode"]) != 1) continue;
            gaze["NativeTargetId"] = target?.LookAtId ?? 0;
            if (target is null || target.LookAtId == 0) gaze["Enabled"] = false;
        }
    }

    private static void ScrubObjectActor(JsonObject item, string prefix)
    {
        string id = prefix + "ActorId";
        // Null with a zero slot selects the normal default. An empty ID is an
        // explicit unresolved binding and must remain distinct.
        if (item[id] is not null || Slot(item[prefix + "ActorSlot"]) != 0) item[id] = "";
    }

    private static void RestoreObjectActor(JsonObject item, string prefix, Dictionary<int, MirrorLocalRole> targets)
    {
        ScrubObjectActor(item, prefix);
        string slot = prefix + "ActorSlot";
        var target = Pick(targets, item[slot]);
        item[slot] = target?.Slot ?? 0;
        if (target != null) item[prefix + "ActorId"] = target.WorkspaceActorId;
    }

    private static void RewriteGroupMembers(JsonArray members, Dictionary<int, MirrorLocalRole> targets)
    {
        const string prefix = "actor-slot:";
        for (int i = members.Count - 1; i >= 0; i--)
        {
            var token = String(members[i]);
            if (token?.StartsWith("actor:", StringComparison.Ordinal) == true)
            {
                members.RemoveAt(i);
                continue;
            }
            if (token?.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
            int end = token.IndexOf(':', prefix.Length);
            if (end == -1 || !int.TryParse(token.AsSpan(prefix.Length, end - prefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out var slot) || !targets.TryGetValue(slot, out var target))
            {
                members.RemoveAt(i);
                continue;
            }
            members[i] = prefix + target.Slot.ToString(CultureInfo.InvariantCulture) + token[end..];
        }
    }

    private static bool CanBindAudio(Audio audio, MirrorLocalAudio? local) =>
        local is not null && IsHash(audio.Sha256) && string.Equals(audio.Sha256, local.Sha256, StringComparison.OrdinalIgnoreCase);

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static IEnumerable<JsonObject> CameraKeys(JsonObject root) =>
        root["Camera"] is JsonObject camera ? Objects(camera["Keyframes"]) : [];

    private static IEnumerable<JsonObject> Objects(JsonNode? value) => value is JsonArray array
        ? array.Select(node => node as JsonObject ?? throw Invalid("Invalid archive record."))
        : [];

    private static MirrorLocalRole? Pick(Dictionary<int, MirrorLocalRole> roles, JsonNode? reference) =>
        roles.GetValueOrDefault(Slot(reference));

    private static int Slot(JsonNode? value) => value is JsonValue number && number.TryGetValue<int>(out var slot) && slot > 0 ? slot : 0;

    private static float ReadFloat(JsonNode? value, float fallback, float max) =>
        value is JsonValue number && number.TryGetValue<float>(out float read) && float.IsFinite(read)
            ? Math.Clamp(read, 0, max) : fallback;

    private static string? String(JsonNode? value) =>
        value is JsonValue text && text.TryGetValue<string>(out var result) ? result : null;

    private static JsonObject Parse(ReadOnlyMemory<byte> archive, MirrorWorkspaceKind kind)
    {
        if (archive.Length is <= 0 or > WorkspaceCodec.MaxDocumentBytes || !WorkspaceCodec.IsWorkspace(archive.Span, kind))
            throw Invalid("Invalid AAA workspace archive.");
        var text = archive.Span;
        if (text is [0xEF, 0xBB, 0xBF, ..]) text = text[3..];
        return JsonNode.Parse(text)!.AsObject();
    }

    private static byte[] Serialize(JsonObject root) => JsonSerializer.SerializeToUtf8Bytes(root);
    private static InvalidDataException Invalid(string message) => new(message);
}
