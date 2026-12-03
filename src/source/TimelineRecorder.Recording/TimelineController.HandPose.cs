#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    internal const int AllHandSpreadFingers = 0b11111;
    internal const float HandSpreadMinimum = -1f;
    internal const float HandSpreadMaximum = 1.5f;
    private static readonly string[] FingerPrefixes = ["j_oya_", "j_hito_", "j_naka_", "j_kusu_", "j_ko_"];

    private static IEnumerable<(ActorBoneId Bone, int Finger, char Segment, float Angle)> HandJoints(
        IReadOnlyList<ActorBoneId> bones, bool right)
    {
        string side = right ? "_r" : "_l";
        foreach (var bone in bones)
        {
            if (bone.Slot != ActorBoneSlot.Character || !bone.Name.EndsWith(side, StringComparison.Ordinal)) continue;
            int finger = Array.FindIndex(FingerPrefixes, prefix => bone.Name.StartsWith(prefix, StringComparison.Ordinal));
            if (finger < 0 || bone.Name.Length <= FingerPrefixes[finger].Length + 2) continue;
            char segment = bone.Name[FingerPrefixes[finger].Length];
            float degrees = finger == 0 ? (segment == 'a' ? 35 : 55) : (segment == 'a' ? 75 : 90);
            // Both hands curl toward the palm along negative local Z.
            yield return (bone, finger, segment, -degrees * (MathF.PI / 180f));
        }
    }

    private bool TryReadFingerTwist(ActorBoneId bone, out ActorBoneRigIdentity rig, out Quaternion visible, out Quaternion twist)
    {
        visible = twist = Quaternion.Identity;
        if (!TryReadSelectedBoneRig(bone, out rig) || ReadSelectedActorBoneRest(bone)?.Rotation is not { } rest ||
            ReadSelectedPoseRotation(bone, rig) is not { } rotation) return false;
        var relative = Quaternion.Normalize(Quaternion.Inverse(rest) * rotation);
        if (!float.IsFinite(relative.LengthSquared())) return false;
        visible = Quaternion.Normalize(rotation);
        // A half-turn around an axis perpendicular to local Z has no unique Z twist. Preserve it as swing.
        twist = FingerTwist(relative, Vector3.UnitZ);
        return true;
    }

    internal float?[] ReadHandCurl(IReadOnlyList<ActorBoneId> bones, bool right)
    {
        var values = new float?[5];
        Span<char> segments = stackalloc char[5];
        segments.Fill(char.MaxValue);
        foreach (var (bone, finger, segment, angle) in HandJoints(bones, right))
        {
            if (segment >= segments[finger] || !TryReadFingerTwist(bone, out _, out _, out var twist)) continue;
            segments[finger] = segment;
            values[finger] = Math.Clamp(2 * MathF.Atan2(twist.Z, twist.W) / angle, -.2f, 1);
        }
        return values;
    }

    internal bool PreviewHandCurl(IReadOnlyList<ActorBoneId> bones, bool right, int? finger, float amount, bool remember)
    {
        if (!float.IsFinite(amount) || SelectedActorWorkspaceEntry is not { } actor ||
            !ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Body) ||
            (!IsBoneEditInGPose && !AllowWorldBonePreview)) return false;
        amount = Math.Clamp(amount, -.2f, 1);
        var edits = new Dictionary<ActorBoneId, ManualBoneEdit>();
        var rigs = new Dictionary<int, ActorBoneRigIdentity>();
        foreach (var (bone, digit, _, angle) in HandJoints(bones, right))
        {
            if (finger.HasValue && finger.Value != digit) continue;
            if (!TryReadFingerTwist(bone, out var rig, out var rotation, out var oldTwist)) return false;
            if (rigs.TryGetValue(bone.Partial, out var previous) && previous != rig) return false;
            rigs[bone.Partial] = rig;
            var newTwist = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angle * amount);
            var value = new ActorBoneAdjustment(null, Quaternion.Normalize(rotation * Quaternion.Conjugate(oldTwist) * newTwist), null);
            if (!TryReadManualBoneBase(actor.Binding, bone, rig, value, out var basis)) return false;
            edits[bone] = new(value, rig, basis);
        }
        return CommitHandRotations(actor, edits, rigs, remember);
    }

    private static Quaternion FingerTwist(Quaternion rotation, Vector3 axis)
    {
        var projected = new Quaternion(axis * Vector3.Dot(new(rotation.X, rotation.Y, rotation.Z), axis), rotation.W);
        return projected.LengthSquared() > 1e-12f
            ? Quaternion.Normalize(rotation.W < 0 ? -projected : projected) : Quaternion.Identity;
    }

    private IEnumerable<(ActorBoneId Bone, Quaternion Reference, Vector3 Axis, float Range)> HandSpreadJoints(
        IReadOnlyList<ActorBoneId> bones, bool right, int fingerMask)
    {
        var joints = HandJoints(bones, right).ToArray();
        foreach (var partial in joints.GroupBy(j => j.Bone.Partial))
        {
            var index = partial.FirstOrDefault(j => j.Finger == 1 && j.Segment == 'a').Bone;
            var little = partial.FirstOrDefault(j => j.Finger == 4 && j.Segment == 'a').Bone;
            if (index.Name == null || little.Name == null ||
                ReadSelectedActorBoneRest(index)?.Position is not { } indexBase ||
                ReadSelectedActorBoneRest(little)?.Position is not { } littleBase) continue;
            var across = indexBase - littleBase;
            if (across.LengthSquared() < 1e-10f) continue;
            across = Vector3.Normalize(across);
            foreach (var (bone, digit, segment, _) in partial)
            {
                if (segment != 'a' || (fingerMask & (1 << digit)) == 0) continue;
                var tip = partial.FirstOrDefault(j => j.Finger == digit && j.Segment == 'b').Bone;
                if (tip.Name == null || ReadSelectedActorBoneRest(bone)?.Rotation is not { } rest ||
                    ReadSelectedActorBoneRest(tip)?.Position is not { } length || length.LengthSquared() < 1e-10f) continue;
                var direction = Vector3.Normalize(length);
                var axis = Vector3.Cross(Vector3.UnitZ, direction);
                if (axis.LengthSquared() < 1e-6f) continue;
                axis = Vector3.Normalize(axis);
                var side = Vector3.Dot(Vector3.Transform(Vector3.Cross(axis, direction), rest), across);
                if (MathF.Abs(side) < .1f) continue;
                if ((side > 0) != (digit < 2)) axis = -axis;
                // The center finger follows the fan with less travel than the outer fingers.
                float angle = digit is 0 or 4 ? 25 : digit == 2 ? 6 : 14;
                yield return (bone, rest, axis, angle * (MathF.PI / 180f));
            }
        }
    }

    internal float? ReadHandSpread(IReadOnlyList<ActorBoneId> bones, bool right, int fingerMask = AllHandSpreadFingers)
    {
        float sum = 0;
        int count = 0;
        foreach (var (bone, rest, axis, range) in HandSpreadJoints(bones, right, fingerMask))
        {
            if (!TryReadFingerTwist(bone, out _, out var visible, out var curl)) continue;
            var spread = FingerTwist(Quaternion.Normalize(Quaternion.Inverse(rest) * visible * Quaternion.Conjugate(curl)), axis);
            sum += Math.Clamp(2 * MathF.Atan2(Vector3.Dot(new(spread.X, spread.Y, spread.Z), axis), spread.W) / range,
                HandSpreadMinimum, HandSpreadMaximum);
            count++;
        }
        return count == 0 ? null : sum / count;
    }

    internal bool PreviewHandSpread(IReadOnlyList<ActorBoneId> bones, bool right, float amount, bool remember,
        int fingerMask = AllHandSpreadFingers)
    {
        if (!float.IsFinite(amount) || SelectedActorWorkspaceEntry is not { } actor ||
            !ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Body) ||
            (!IsBoneEditInGPose && !AllowWorldBonePreview)) return false;
        amount = Math.Clamp(amount, HandSpreadMinimum, HandSpreadMaximum);
        var edits = new Dictionary<ActorBoneId, ManualBoneEdit>();
        var rigs = new Dictionary<int, ActorBoneRigIdentity>();
        foreach (var (bone, rest, axis, range) in HandSpreadJoints(bones, right, fingerMask))
        {
            if (!TryReadFingerTwist(bone, out var rig, out var visible, out var curl) ||
                rigs.TryGetValue(bone.Partial, out var previous) && previous != rig) return false;
            var swing = Quaternion.Normalize(Quaternion.Inverse(rest) * visible * Quaternion.Conjugate(curl));
            if (swing.W < 0) swing = -swing;
            var otherSwing = new Vector3(swing.X, swing.Y, 0);
            otherSwing -= axis * Vector3.Dot(otherSwing, axis);
            // Keep the swing in the plane perpendicular to local Z. Multiplying
            // two swings would introduce a new Z twist and alter the curl.
            float weight = MathF.Max(swing.W, 1e-6f);
            float halfAngle = range * amount * .5f;
            var spread = Quaternion.Normalize(new Quaternion(otherSwing + axis * (weight * MathF.Tan(halfAngle)), weight));
            var value = new ActorBoneAdjustment(null, Quaternion.Normalize(rest * spread * curl), null);
            if (!TryReadManualBoneBase(actor.Binding, bone, rig, value, out var basis)) return false;
            rigs[bone.Partial] = rig;
            edits[bone] = new(value, rig, basis);
        }
        return CommitHandRotations(actor, edits, rigs, remember);
    }

    internal bool ResetHandPose(IReadOnlyList<ActorBoneId> bones, bool right, int? finger = null)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || SelectedBoneDraft is not { } draft ||
            !ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Body)) return false;
        var edits = HandJoints(bones, right).Where(j => finger == null || j.Finger == finger)
            .Select(j => j.Bone).Distinct().Where(bone => draft.Values.GetValueOrDefault(bone).Value.Rotation.HasValue).ToArray();
        if (edits.Length == 0) return false;
        return TryCommitBoneDraft(actor, remember: true, () =>
        {
            var working = SelectedBoneDraft!;
            foreach (var bone in edits)
            {
                var edit = working.Values[bone];
                var value = edit.Value with { Rotation = null };
                if (value.IsEmpty) working.Remove(bone);
                else working.SetValue(bone, value, edit.Rig, merge: false, edit.BasePose);
            }
            if (!working.HasContent) boneDrafts.Remove(actor.Id);
            return true;
        });
    }

    private bool CommitHandRotations(TimelineRecorder.Entities.TimelineActorEntity actor,
        Dictionary<ActorBoneId, ManualBoneEdit> edits, Dictionary<int, ActorBoneRigIdentity> rigs, bool remember)
    {
        if (edits.Count == 0) return false;
        foreach (var (partial, expected) in rigs)
            if (!TryReadEditableBoneRig(actor.Binding, partial, out var current) || current != expected) return false;

        if (remember) BeginBoneDraftEdit();
        PausePlaybackForPoseEdit();
        var draft = GetActorBoneDraft(actor, edits.Keys.First(), updateFocus: false);
        foreach (var (bone, edit) in edits)
            draft.SetValue(bone, edit.Value, edit.Rig, merge: true, edit.BasePose);
        PublishBonePreview();
        return true;
    }
}
