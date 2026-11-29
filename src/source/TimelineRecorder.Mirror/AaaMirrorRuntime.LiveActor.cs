#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading.Tasks;
using TimelineRecorder.Entities;
using TimelineRecorder.Mirror.V3;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    internal sealed record LiveRootEditState(Vector3 Position, float Yaw, Quaternion? Rotation);
    private sealed record RootInputs(MirrorActorRoot Root, long Profile);
    private static readonly JsonSerializerOptions RootJson = new(JsonSerializerDefaults.Web) { IncludeFields = true };
    private readonly Dictionary<(Guid Role, string Channel), (object Value, long Version)> rootEdits = [];
    private readonly Dictionary<(Guid Role, string Channel), long> appliedEdits = [];
    private IReadOnlyDictionary<string, (Guid Role, RootInputs Inputs)> rootInspector =
        new Dictionary<string, (Guid, RootInputs)>();
    private Task<MirrorWriteResult>? rootWrite;

    internal LiveRootEditState? ReadRootEditState(TimelineActorEntity actor)
    {
        if (!System.Threading.Volatile.Read(ref rootInspector).TryGetValue(actor.Id, out var state)) return null;
        return new(state.Inputs.Root.Position, state.Inputs.Root.Yaw, state.Inputs.Root.Rotation);
    }

    internal void EditRoot(TimelineActorEntity actor, string channel, object value)
    {
        if (!System.Threading.Volatile.Read(ref rootInspector).TryGetValue(actor.Id, out var state) ||
            state.Inputs.Root.Versions?.TryGetValue(channel, out long version) != true) return;
        commands.Enqueue(() => rootEdits[(state.Role, channel)] = (value, version));
    }

    private void AdvanceRootEdits(string? layout)
    {
        var session = room!;
        var inspector = new Dictionary<string, (Guid, RootInputs)>();
        foreach (var (role, actor) in actors)
        {
            if (!session.Receiver.View.Actors.TryGetValue(role, out var stream) || stream.State is not { } state ||
                stream.Profile.Data.GetProperty("layoutId").GetString() != layout ||
                !stream.Profile.Data.TryGetProperty("editableRoot", out var enabled) ||
                enabled.ValueKind != JsonValueKind.True) continue;
            var root = state.Data.GetProperty("root").Deserialize<MirrorActorRoot>(RootJson);
            if (root?.Versions == null || root.Authors == null) continue;
            if (!writing.Contains(role))
            {
                inspector[actor.Id] = (role, new(root, stream.Profile.Revision));
                continue;
            }
            if (!editor.TryReadSharedVirtualRoot(actor, out var output)) continue;
            var position = HasRemote("position", out var p);
            var yaw = HasRemote("yaw", out var y);
            var rotation = HasRemote("rotation", out var r);
            if (!position && !yaw && !rotation) continue;
            if (position) output.Position = root.Position;
            if (yaw) output.Rotation = root.Yaw;
            if (rotation) output.ModelRotation = root.Rotation;
            if (!editor.ApplySharedVirtualRoot(actor, output)) continue;
            if (position) appliedEdits[(role, "position")] = p;
            if (yaw) appliedEdits[(role, "yaw")] = y;
            if (rotation) appliedEdits[(role, "rotation")] = r;

            bool HasRemote(string channel, out long observed)
            {
                observed = root.Versions.GetValueOrDefault(channel);
                return root.Authors.TryGetValue(channel, out var author) && author != session.Member.Id &&
                    observed > appliedEdits.GetValueOrDefault((role, channel));
            }
        }
        System.Threading.Volatile.Write(ref rootInspector, inspector);
        if (rootWrite is { IsCompleted: true } previous)
        {
            if (!previous.IsCompletedSuccessfully) Observe(previous);
            rootWrite = null;
        }
        if (rootWrite != null || rootEdits.Count == 0) return;
        var (target, proposal) = rootEdits.First();
        rootEdits.Remove(target);
        var match = inspector.Values.FirstOrDefault(item => item.Item1 == target.Role);
        if (match.Item2 is not { } input || proposal.Version != input.Root.Versions?.GetValueOrDefault(target.Channel))
            return;
        var payload = JsonSerializer.SerializeToElement(new { channel = target.Channel, value = proposal.Value }, RootJson);
        rootWrite = session.PatchRootAsync(target.Role, input.Profile, proposal.Version, payload, stop!.Token);
    }

    private void ClearRootEdits()
    {
        if (rootWrite != null) Observe(rootWrite);
        rootWrite = null;
        rootEdits.Clear();
        appliedEdits.Clear();
        System.Threading.Volatile.Write(ref rootInspector, new Dictionary<string, (Guid, RootInputs)>());
    }
}
