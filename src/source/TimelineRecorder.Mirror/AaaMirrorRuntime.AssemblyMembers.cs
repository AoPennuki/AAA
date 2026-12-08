#nullable enable
using System;
using System.Collections.Generic;
using Brio.Services.Timeline;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    // Earlier relays store each member in world coordinates. Keep the editable pose in its
    // parent's space so a delayed receipt cannot be applied as a second parent transform.
    private sealed class FlatRoomMember(string parentId, WorldObjectKeyframe authored)
    {
        internal readonly string ParentId = parentId;
        internal WorldObjectKeyframe Authored = authored;
        internal WorldObjectKeyframe Local = authored;
        internal SceneObjectFrame? ConfirmedWorld;
        internal readonly Dictionary<string, long> Seen = new(StringComparer.Ordinal);
    }

    private static bool IsTransformChannel(string? channel) => channel is "position" or "rotation" or "scale";

    private bool UsesWorldSpaceMember(SceneObjectEntry entry) =>
        room?.SupportsSceneAssemblies == false && editor.IsSceneAssemblyMember(entry);

    private FlatRoomMember GetFlatRoomMember(LiveObject state, SceneObjectEntry entry) =>
        state.Member is { } member && member.ParentId == entry.ParentAssemblyId ? member :
            state.Member = new(entry.ParentAssemblyId!, editor.AuthoredSceneFrame(entry).Value);

    private SceneObjectFrame? CaptureFlatMember(LiveObject state, SceneObjectEntry entry)
    {
        if (!UsesWorldSpaceMember(entry))
        {
            state.Member = null;
            return null;
        }
        var member = GetFlatRoomMember(state, entry);
        var frame = editor.AuthoredSceneFrame(entry).Clone();
        var authored = frame.Value;
        if (member.Authored.Position != authored.Position) member.Local.Position = authored.Position;
        if (member.Authored.Rotation != authored.Rotation) member.Local.Rotation = authored.Rotation;
        if (member.Authored.Scale != authored.Scale) member.Local.Scale = authored.Scale;
        member.Authored = authored;
        SetMemberTransform(frame, member.Local);
        return frame;
    }

    private static void SetMemberTransform(SceneObjectFrame frame, WorldObjectKeyframe transform)
    {
        var value = frame.Value;
        value.Position = transform.Position;
        value.Rotation = transform.Rotation;
        value.Scale = transform.Scale;
        frame.Value = value;
    }

    private void AcceptMemberEdits(LiveObject state, SceneObjectEntry entry, MirrorReplicaView view)
    {
        var member = state.Member!;
        var confirmed = state.Confirmed!.Value;
        bool position = FromPeer("position");
        bool rotation = FromPeer("rotation");
        bool scale = FromPeer("scale");
        if (!position && !rotation && !scale) return;
        if (position) member.Local.Position = confirmed.Position;
        if (rotation) member.Local.Rotation = confirmed.Rotation;
        if (scale) member.Local.Scale = confirmed.Scale;

        // Accepting another editor's value is not itself an outgoing edit.
        if (state.Captured is { } captured)
        {
            var applied = state.Confirmed.Clone();
            SetMemberTransform(applied, member.Local);
            var world = editor.RoomMemberWorldFrame(entry, applied).Value;
            var baseline = captured.Value;
            if (position) baseline.Position = world.Position;
            if (rotation) baseline.Rotation = world.Rotation;
            if (scale) baseline.Scale = world.Scale;
            captured.Value = baseline;
        }

        bool FromPeer(string channel)
        {
            long revision = view.ProjectRevisions.GetValueOrDefault(AaaSharedScene.LiveKey(state.WireId, channel));
            if (revision <= member.Seen.GetValueOrDefault(channel) || state.Pending.ContainsKey(channel)) return false;
            member.Seen[channel] = revision;
            return true;
        }
    }

    private SceneObjectFrame? ConfirmedEditorFrame(LiveObject state, SceneObjectEntry entry) =>
        state.Member?.ConfirmedWorld is { } confirmed ? editor.RoomMemberLocalFrame(entry, confirmed) : state.Confirmed;
}
