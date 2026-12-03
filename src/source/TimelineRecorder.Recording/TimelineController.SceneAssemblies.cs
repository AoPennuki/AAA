#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private SceneObjectEntry? ParentAssembly(SceneObjectEntry entry) =>
        entry.ParentAssemblyId is { } id ? sceneObjects.Find(candidate => candidate.IsAssembly && candidate.Id == id) : null;

    internal bool IsSceneAssemblyMember(SceneObjectEntry entry) => ParentAssembly(entry) != null;

    internal IReadOnlyList<SceneObjectEntry> SceneAssemblyMembers(string id) =>
        sceneObjects.Where(entry => entry.ParentAssemblyId == id && !entry.IsAssembly).ToArray();

    internal bool CanGroupSceneObject(SceneObjectEntry entry) =>
        entry.Kind is SceneObjectKind.Model or SceneObjectKind.Furniture or SceneObjectKind.Prop &&
        ParentAssembly(entry) == null && !IsRoomSceneReplica(entry) && !IsLiveSceneMirror(entry);

    internal SceneObjectEntry? CreateSceneAssembly(IEnumerable<string> selected, string name)
    {
        if (IsDirectorPlaying) return null;
        var ids = selected.ToHashSet(StringComparer.Ordinal);
        var members = sceneObjects.Where(entry => ids.Contains(entry.Id) && CanGroupSceneObject(entry)).ToArray();
        if (members.Length < 2 || members.Length != ids.Count) return null;
        float time = SceneOutputTime;
        var pivot = members.Aggregate(Vector3.Zero, (sum, member) => sum + member.Sample(time).Value.Position) / members.Length;
        if (!float.IsFinite(pivot.LengthSquared())) return null;

        BeginTimelineEdit();
        var assembly = new SceneObjectEntry
        {
            Kind = SceneObjectKind.Assembly,
            Name = string.IsNullOrWhiteSpace(name) ? "自定义组合" : name.Trim(),
            AssemblyPivot = pivot,
        };
        var value = assembly.Initial.Value;
        value.Position = pivot;
        assembly.Initial.Value = value;
        sceneObjects.Add(assembly);
        foreach (var entry in members) entry.ParentAssemblyId = assembly.Id;
        SelectSceneObject(assembly.Id);
        return assembly;
    }

    private SceneObjectFrame AssemblyFrame(SceneObjectEntry parent, float time, bool editing) =>
        roomSceneFrames.GetValueOrDefault(parent.Id) ?? sharedSceneObjects.GetValueOrDefault(parent.Id).LiveOutput?.Initial ??
        (parent.DisabledTracks.Contains("scene-transform") ? parent.Initial :
        editing && !IsDirectorPlaying && parent.Id == SelectedSceneObjectId && time == DirectorCurrentTime
            ? SceneObjectEditorFrame(parent) : parent.Sample(time));

    internal static void ComposeAssemblyFrame(SceneObjectFrame child, SceneObjectFrame parent, Vector3 pivot)
    {
        var value = child.Value;
        var root = parent.Value;
        value.Position = root.Position + Vector3.Transform((value.Position - pivot) * root.Scale, root.Rotation);
        value.Rotation = Quaternion.Normalize(root.Rotation * value.Rotation);
        value.Scale *= root.Scale;
        child.Value = value;
    }

    private bool ReadAssemblyLocal(SceneObjectEntry entry, SceneObjectFrame frame, bool keepCollapsedAxes = false)
    {
        if (ParentAssembly(entry) is not { AssemblyPivot: { } pivot } parent) return true;
        var parentFrame = AssemblyFrame(parent, SceneOutputTime, editing: false);
        var root = parentFrame.Value;
        bool collapsed = Math.Abs(root.Scale.X) < .00001f || Math.Abs(root.Scale.Y) < .00001f || Math.Abs(root.Scale.Z) < .00001f;
        if (collapsed && !keepCollapsedAxes) return false;
        var value = frame.Value;
        var inverse = Quaternion.Inverse(root.Rotation);
        var position = Vector3.Transform(value.Position - root.Position, inverse);
        if (collapsed)
        {
            // On an axis with no extent the wire coordinate cannot recover the child's local value.
            var prior = SceneObjectEditorFrame(entry).Value;
            value.Position = pivot + Divide(position, prior.Position - pivot);
            value.Scale = Divide(value.Scale, prior.Scale);
        }
        else
        {
            value.Position = pivot + position / root.Scale;
            value.Scale /= root.Scale;
        }
        value.Rotation = Quaternion.Normalize(inverse * value.Rotation);
        frame.Value = value;
        if (!parent.Enabled || !parentFrame.Visible) frame.Visible = SceneObjectEditorFrame(entry).Visible;
        return true;

        Vector3 Divide(Vector3 vector, Vector3 fallback) => new(
            Math.Abs(root.Scale.X) < .00001f ? fallback.X : vector.X / root.Scale.X,
            Math.Abs(root.Scale.Y) < .00001f ? fallback.Y : vector.Y / root.Scale.Y,
            Math.Abs(root.Scale.Z) < .00001f ? fallback.Z : vector.Z / root.Scale.Z);
    }

    internal SceneObjectFrame RoomMemberWorldFrame(SceneObjectEntry entry, SceneObjectFrame local) =>
        VisibleSceneFrame(entry, local, SceneOutputTime);

    internal SceneObjectFrame RoomMemberLocalFrame(SceneObjectEntry entry, SceneObjectFrame world)
    {
        var local = world.Clone();
        ReadAssemblyLocal(entry, local, keepCollapsedAxes: true);
        if (!entry.Enabled) local.Visible = SceneObjectEditorFrame(entry).Visible;
        return local;
    }

    private void EvaluateAssemblyMembers(SceneObjectEntry parent, float time, bool preview, SceneObjectFrame? frame = null)
    {
        frame ??= AssemblyFrame(parent, time, preview);
        foreach (var child in SceneAssemblyMembers(parent.Id))
            EvaluateSceneObject(child, time, useEditorPreview: preview, assemblyOverride: frame);
    }

    private void DissolveSceneAssembly(SceneObjectEntry entry)
    {
        var members = SceneAssemblyMembers(entry.Id);
        if (entry.AssemblyPivot is { } pivot)
        {
            var parent = AssemblyFrame(entry, SceneOutputTime, editing: false);
            foreach (var member in members)
            {
                ComposeAssemblyFrame(member.Initial, parent, pivot);
                foreach (var key in member.Keys) ComposeAssemblyFrame(key, parent, pivot);
                member.ParentAssemblyId = null;
                member.UseAsSkyLayer |= entry.UseAsSkyLayer;
            }
        }
        DropSceneObjects([entry]);
        foreach (var member in members) EvaluateSceneObject(member, SceneOutputTime);
    }

    private static void RemapSceneAssemblyParents(IEnumerable<SceneObjectEntry> entries,
        IReadOnlyDictionary<string, string> parents)
    {
        foreach (var entry in entries)
            if (entry.ParentAssemblyId is { } parent)
                entry.ParentAssemblyId = parents.GetValueOrDefault(parent);
    }
}
