#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading.Tasks;
using TimelineRecorder.Entities;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    internal sealed record LiveRootEditState(Vector3 Position, float Yaw, Quaternion? Rotation);
    private sealed record RootInputs(MirrorActorRoot Root, long Profile, long Epoch, AaaMirrorRoomSession Session,
        LiveRootEditState? Draft = null);
    private sealed record RootChange(object Value, long Version);
    private sealed class RootEdit(string actorId, long profile, long epoch)
    {
        internal readonly string ActorId = actorId;
        internal readonly long Profile = profile;
        internal readonly long Epoch = epoch;
        internal RootChange? Next;
        internal RootChange? Sent;
        internal Task<MirrorWriteResult>? Receipt;
    }
    private static readonly JsonSerializerOptions RootJson = new(JsonSerializerDefaults.Web) { IncludeFields = true };
    private readonly Dictionary<(Guid Role, string Channel), RootEdit> rootEdits = [];
    private readonly Dictionary<(Guid Role, string Channel), (long Version, long Epoch)> appliedEdits = [];
    private IReadOnlyDictionary<string, (Guid Role, RootInputs Inputs)> rootInspector =
        new Dictionary<string, (Guid, RootInputs)>();
    internal LiveRootEditState? ReadRootEditState(TimelineActorEntity actor) => ReadRootEditState(actor, includeDraft: false);

    internal LiveRootEditState? ReadRootEditState(TimelineActorEntity actor, bool includeDraft)
    {
        if (!System.Threading.Volatile.Read(ref rootInspector).TryGetValue(actor.Id, out var state)) return null;
        return includeDraft && state.Inputs.Draft is { } draft ? draft :
            new(state.Inputs.Root.Position, state.Inputs.Root.Yaw, state.Inputs.Root.Rotation);
    }

    internal void EditRoot(TimelineActorEntity actor, string channel, object value)
    {
        if (!System.Threading.Volatile.Read(ref rootInspector).TryGetValue(actor.Id, out var state) ||
            state.Inputs.Root.Versions?.TryGetValue(channel, out long version) != true) return;
        commands.Enqueue(() =>
        {
            if (room != state.Inputs.Session) return;
            var key = (state.Role, channel);
            if (!rootEdits.TryGetValue(key, out var edit) || edit.Profile != state.Inputs.Profile ||
                edit.Epoch != state.Inputs.Epoch || edit.ActorId != actor.Id)
            {
                if (edit?.Receipt != null) Observe(edit.Receipt);
                rootEdits[key] = edit = new(actor.Id, state.Inputs.Profile, state.Inputs.Epoch);
            }
            edit.Next = new(value, version);
        });
    }

    private void AdvanceRootEdits(string? layout)
    {
        var session = room!;
        var inspector = new Dictionary<string, (Guid Role, RootInputs Inputs)>();
        foreach (var (role, actor) in actors)
        {
            long epoch = session.ReadControlEpoch(role);
            if (!session.Receiver.View.Actors.TryGetValue(role, out var stream) || stream.State is not { } state ||
                stream.Profile.Revision < epoch || state.ProfileRevision != stream.Profile.Revision ||
                stream.Profile.Data.GetProperty("layoutId").GetString() != layout ||
                !stream.Profile.Data.TryGetProperty("editableRoot", out var enabled) ||
                enabled.ValueKind != JsonValueKind.True) continue;
            var root = state.Data.GetProperty("root").Deserialize<MirrorActorRoot>(RootJson);
            if (root?.Versions == null || root.Authors == null) continue;
            if (!writing.Contains(role))
            {
                inspector[actor.Id] = (role, new(root, stream.Profile.Revision, epoch, session));
                continue;
            }
            if (!session.CanCaptureActor(role)) continue;
            if (directorClaims.ContainsKey(actor))
            {
                // An edit accepted just as the director took over must not
                // compete with its sampling or apply after the show ends.
                foreach (string channel in root.Versions.Keys)
                    if (!IsPending(channel) && IsUnapplied(channel, out long version))
                        appliedEdits[(role, channel)] = (version, epoch);
                continue;
            }
            if (!editor.TryReadSharedVirtualRoot(actor, out var output)) continue;
            var position = IsUnapplied("position", out var p);
            var yaw = IsUnapplied("yaw", out var y);
            var rotation = IsUnapplied("rotation", out var r);
            if (!position && !yaw && !rotation) continue;
            if (position) output.Position = root.Position;
            if (yaw) output.Rotation = root.Yaw;
            if (rotation) output.ModelRotation = root.Rotation;
            if (!editor.ApplySharedVirtualRoot(actor, output)) continue;
            if (position) Confirm("position", p);
            if (yaw) Confirm("yaw", y);
            if (rotation) Confirm("rotation", r);

            bool IsPending(string channel) => root.PendingEdits?.Contains(channel, StringComparer.Ordinal) == true;

            bool IsUnapplied(string channel, out long observed)
            {
                observed = root.Versions.GetValueOrDefault(channel);
                var prior = appliedEdits.GetValueOrDefault((role, channel));
                return observed > 0 && (prior.Epoch != epoch || observed > prior.Version) &&
                    (IsPending(channel) || root.Authors.TryGetValue(channel, out var author) && author != session.Member.Id);
            }

            void Confirm(string channel, long version)
            {
                appliedEdits[(role, channel)] = (version, epoch);
                if (IsPending(channel)) session.ConfirmRootEdit(role, channel, version, epoch);
            }
        }
        if (rootEdits.Count != 0) AdvanceRootChanges(session, inspector);
        System.Threading.Volatile.Write(ref rootInspector, inspector);
    }

    private void AdvanceRootChanges(AaaMirrorRoomSession session, Dictionary<string, (Guid Role, RootInputs Inputs)> inspector)
    {
        foreach (var (key, edit) in rootEdits.ToArray())
        {
            var (role, channel) = key;
            if (!inspector.TryGetValue(edit.ActorId, out var target) || role != target.Role ||
                target.Inputs.Profile != edit.Profile || target.Inputs.Epoch != edit.Epoch ||
                target.Inputs.Root.Versions?.TryGetValue(channel, out long version) != true)
            {
                if (edit.Receipt != null) Observe(edit.Receipt);
                rootEdits.Remove(key);
                continue;
            }
            var input = target.Inputs;
            bool ourVersion = input.Root.Authors!.TryGetValue(channel, out var author) && author == session.Member.Id;
            if (edit.Receipt is { IsCompleted: true } receipt)
            {
                long? accepted = receipt.IsCompletedSuccessfully && receipt.Result.Accepted ? receipt.Result.ProjectRevision : null;
                if (!receipt.IsCompletedSuccessfully) Observe(receipt);
                // The acknowledgement and the subscribed scene arrive on different connections.
                // Continue a drag only across the exact property revision accepted for our previous input.
                if (accepted == null || version >= accepted)
                {
                    if (edit.Next is { } next && next.Version == edit.Sent!.Version)
                        edit.Next = accepted == version && ourVersion ? next with { Version = version } : null;
                    edit.Receipt = null;
                    edit.Sent = null;
                }
            }
            if (edit.Receipt == null)
            {
                if (edit.Next is not { } pending || pending.Version != version)
                {
                    rootEdits.Remove(key);
                    continue;
                }
                var payload = JsonSerializer.SerializeToElement(new { channel, value = pending.Value }, RootJson);
                edit.Sent = pending;
                edit.Next = null;
                edit.Receipt = session.PatchRootAsync(role, edit.Profile, version, payload, edit.Epoch, stop!.Token);
            }
            // ImGui applies a drag delta to the displayed value. Keep the local control under the
            // mouse while its write travels. The actor and exported projects use confirmed state.
            var latest = edit.Next ?? edit.Sent!;
            if (latest.Version != version && !ourVersion) continue;
            var display = input.Draft ?? new(input.Root.Position, input.Root.Yaw, input.Root.Rotation);
            display = (channel, latest.Value) switch
            {
                ("position", Vector3 pos) => display with { Position = pos },
                ("yaw", float yaw) => display with { Yaw = yaw },
                ("rotation", Quaternion rotation) => display with { Rotation = rotation },
                _ => display,
            };
            inspector[edit.ActorId] = (role, input with { Draft = display });
        }
    }

    private void ClearRootEdits()
    {
        foreach (var edit in rootEdits.Values)
            if (edit.Receipt != null) Observe(edit.Receipt);
        rootEdits.Clear();
        appliedEdits.Clear();
        System.Threading.Volatile.Write(ref rootInspector, new Dictionary<string, (Guid, RootInputs)>());
    }
}
