#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private readonly record struct FaceExpressionVector(Vector3 Position, Vector3 Rotation, Vector3 Scale)
    {
        internal float Dot(FaceExpressionVector other) => Vector3.Dot(Position, other.Position) +
            Vector3.Dot(Rotation, other.Rotation) + Vector3.Dot(Scale, other.Scale);
        internal float LengthSquared => Dot(this);
        public static FaceExpressionVector operator -(FaceExpressionVector left, FaceExpressionVector right) =>
            new(left.Position - right.Position, left.Rotation - right.Rotation, left.Scale - right.Scale);
        public static FaceExpressionVector operator *(FaceExpressionVector value, float amount) =>
            new(value.Position * amount, value.Rotation * amount, value.Scale * amount);
    }

    private sealed class FaceDraft(ActorFaceBinding[] bindings, ActorFaceExpressionBinding[] expressions,
        IReadOnlyDictionary<ActorBoneId, FaceBoneState> bones, IReadOnlyDictionary<ActorFaceControl, float> measured,
        float eyeSpan, ActorBoneRigIdentity rig, (ActorBoneTrack Track, int Version)[] sourceTracks, float sampleTime, bool additive)
    {
        internal ActorBoneRigIdentity Rig { get; } = rig;
        internal int Partial => bindings[0].Bone.Partial;
        internal bool Additive { get; } = additive;
        private readonly Dictionary<ActorFaceControl, float> sliders = new();
        private float checkedTime = sampleTime;
        internal Dictionary<ActorBoneId, ActorBoneAdjustment> Pose { get; private set; } = new();

        internal FaceDraft Clone()
        {
            var clone = new FaceDraft(bindings, expressions, bones, measured, eyeSpan, Rig, sourceTracks, checkedTime, Additive);
            foreach (var slider in sliders) clone.sliders.Add(slider.Key, slider.Value);
            clone.Pose = new(Pose);
            return clone;
        }

        internal void CarryEditsFrom(FaceDraft previous)
        {
            foreach (var slider in previous.sliders) sliders[slider.Key] = slider.Value;
            Pose = BuildPose(includeUntouched: false);
        }

        internal bool MatchesNativePose(ActorBinding actor, IActorBoneDriver driver, ActorAnimationTimeline timeline, float time)
        {
            int index = 0;
            foreach (var track in timeline.BoneTracks)
            {
                if (ActorBoneLanes.For(track) != ActorBoneLanes.Face) continue;
                if (index >= sourceTracks.Length || sourceTracks[index++] != (track, track.MutationVersion)) return false;
            }
            if (index != sourceTracks.Length) return false;
            foreach (var (bone, state) in bones)
            {
                if (state.Tracks.Length != 0 && (time != checkedTime || state.Tracks.Any(track => track.Bone != bone)))
                {
                    var sampled = SampleFaceBoneTracks(state.Tracks, actor, driver, bone, state.Rest, time);
                    if (sampled.Value != state.Sampled || state.Keyed && sampled.BasePose != state.BasePose) return false;
                }
                if (state.Keyed || ActorFaceControls.IsEyelidBone(bone) || ActorFaceControls.IsEyeballBone(bone)) continue;
                if (!driver.TryReadUnmodified(actor, bone, out var current)) continue;
                if (!SamePose(state.Original, current)) return false;
            }
            checkedTime = time;
            return true;
        }

        private static bool SamePose(ActorBoneAdjustment left, ActorBoneAdjustment right) =>
            left.Position is { } lp && right.Position is { } rp && Vector3.DistanceSquared(lp, rp) <= 1e-8f &&
            left.Rotation is { } lr && right.Rotation is { } rr && MathF.Abs(Quaternion.Dot(lr, rr)) >= .999999f &&
            left.Scale is { } ls && right.Scale is { } rs && Vector3.DistanceSquared(ls, rs) <= 1e-8f;

        internal Dictionary<ActorFaceControl, float> ReadControls() =>
            measured.ToDictionary(item => item.Key, item => sliders.GetValueOrDefault(item.Key, item.Value));

        internal bool HasOverride(ActorFaceControl control) => sliders.ContainsKey(control);
        internal bool HasOverrides => sliders.Count != 0;

        internal ActorFaceOverride[] CopyOverrides() => sliders.OrderBy(pair => pair.Key)
            .Select(pair => new ActorFaceOverride(pair.Key, pair.Value)).ToArray();

        internal void ApplyOverrides(IReadOnlyList<ActorFaceOverride> controls)
        {
            foreach (var item in controls)
                if (measured.ContainsKey(item.Control)) sliders[item.Control] = item.Amount;
            Pose = BuildPose(includeUntouched: false);
        }

        internal bool HasSameOverrides(FaceDraft other) => Rig == other.Rig && sliders.Count == other.sliders.Count &&
            sliders.All(pair => other.sliders.TryGetValue(pair.Key, out float value) && value == pair.Value);

        internal bool Reset(ActorFaceControl control, ActorFaceControl? paired)
        {
            bool changed = sliders.Remove(control);
            if (paired is { } other) changed |= sliders.Remove(other);
            if (changed) Pose = BuildPose(includeUntouched: false);
            return changed;
        }

        internal ActorBoneAdjustment BasePose(ActorBoneId bone)
        {
            if (!bones.TryGetValue(bone, out var state)) return default;
            var basis = ActorFaceControls.IsEyeballBone(bone) || ActorFaceControls.IsEyelidBone(bone)
                ? state.Rest : state.Native;
            return basis.Overlay(state.Rest.Overlay(state.BasePose).ForChannels(state.Sampled));
        }

        internal bool Set(ActorFaceControl control, float amount)
        {
            if (!measured.ContainsKey(control) ||
                sliders.TryGetValue(control, out float previous) && previous == amount) return false;
            sliders[control] = amount;
            Pose = BuildPose(includeUntouched: false);
            return true;
        }

        internal void SetNeutral()
        {
            foreach (var control in expressions.Select(binding => binding.Control).Distinct())
                if (sliders.ContainsKey(control)) sliders[control] = 0;
            foreach (var binding in bindings)
            {
                if (!ActorFaceControls.IsEyelid(binding.Control) || sliders.ContainsKey(binding.Control) || bones[binding.Bone].Keyed)
                    sliders[binding.Control] = 0;
            }
            Pose = BuildPose(includeUntouched: false);
        }

        internal Dictionary<ActorBoneId, ActorBoneAdjustment> BuildPose(bool includeUntouched)
        {
            var pose = new Dictionary<ActorBoneId, ActorBoneAdjustment>();
            foreach (var group in bindings.GroupBy(binding => binding.Bone))
            {
                var bone = bones[group.Key];
                if (ActorFaceControls.IsEyeball(group.First().Control))
                {
                    if (!group.Any(binding => sliders.ContainsKey(binding.Control))) continue;
                    var basis = bone.EyeBasis(Additive);
                    var current = bone.Sampled.Rotation is { } keyed
                        ? ActorFaceControls.MeasureEyeball(basis, keyed) : Vector2.Zero;
                    foreach (var binding in group)
                    {
                        if (!sliders.TryGetValue(binding.Control, out float amount)) continue;
                        if (binding.Control is ActorFaceControl.LeftEyeHorizontal or ActorFaceControl.RightEyeHorizontal)
                            current.X += amount - measured[binding.Control];
                        else
                            current.Y += amount - measured[binding.Control];
                    }
                    pose[group.Key] = new(null, ActorFaceControls.ComposeEyeball(basis, current.X, current.Y), null);
                    continue;
                }
                var delta = Vector4.Zero;
                bool position = false, rotation = false, eyelid = false;
                foreach (var binding in group)
                {
                    bool isLid = ActorFaceControls.IsEyelid(binding.Control);
                    eyelid |= isLid;
                    bool edited = sliders.TryGetValue(binding.Control, out float amount);
                    // A general expression key must leave an untouched eyelid
                    // available to the native blink animation.
                    if (!edited && (!includeUntouched || (isLid && !bone.Keyed))) continue;
                    position |= binding.Offset != Vector3.Zero;
                    rotation |= binding.Pitch != 0;
                    if (edited) delta += binding.Basis * (amount - measured[binding.Control]);
                }
                if (position || rotation)
                {
                    var baseline = eyelid && !bone.Keyed ? bone.Rest : bone.Original;
                    pose[group.Key] = ActorFaceControls.Compose(baseline, delta, eyeSpan, position, rotation,
                        group.Any(binding => ActorFaceControls.IsMouthControl(binding.Control)));
                }
            }
            foreach (var group in expressions.GroupBy(binding => binding.Bone))
            {
                var bone = bones[group.Key];
                var current = pose.GetValueOrDefault(group.Key);
                Vector3 position = current.Position ?? bone.Original.Position!.Value;
                Quaternion rotation = current.Rotation ?? bone.Original.Rotation!.Value;
                Vector3 scale = current.Scale ?? bone.Original.Scale!.Value;
                bool positionChanged = current.Position.HasValue, rotationChanged = current.Rotation.HasValue;
                bool scaleChanged = current.Scale.HasValue;
                foreach (var binding in group)
                {
                    bool edited = sliders.TryGetValue(binding.Control, out float amount);
                    if (!edited && (!includeUntouched || ActorFaceControls.IsEyelidBone(group.Key) && !bone.Keyed)) continue;
                    positionChanged |= binding.Position.LengthSquared() > 1e-12f;
                    rotationChanged |= MathF.Abs(Quaternion.Dot(binding.Rotation, Quaternion.Identity)) < .999999f;
                    scaleChanged |= Vector3.DistanceSquared(binding.Scale, Vector3.One) > 1e-12f;
                    if (!edited) continue;
                    float previous = measured.GetValueOrDefault(binding.Control);
                    if (MathF.Abs(amount - previous) < 1e-7f) continue;
                    position += binding.Position * (amount - previous);
                    var targetRotation = Quaternion.Slerp(Quaternion.Identity, binding.Rotation, amount);
                    var previousRotation = Quaternion.Slerp(Quaternion.Identity, binding.Rotation, previous);
                    rotation = Quaternion.Normalize(rotation * targetRotation * Quaternion.Inverse(previousRotation));
                    var targetScale = Vector3.Lerp(Vector3.One, binding.Scale, amount);
                    var previousScale = Vector3.Lerp(Vector3.One, binding.Scale, previous);
                    scale *= new Vector3(targetScale.X / previousScale.X, targetScale.Y / previousScale.Y,
                        targetScale.Z / previousScale.Z);
                }
                if (positionChanged || rotationChanged || scaleChanged)
                    pose[group.Key] = new(positionChanged ? position : null,
                        rotationChanged ? rotation : null, scaleChanged ? scale : null);
            }
            return pose;
        }
    }

    private readonly record struct FaceBoneState(ActorBoneAdjustment Rest, ActorBoneAdjustment Native, ActorBoneAdjustment Original,
        ActorBoneAdjustment Sampled, ActorBoneAdjustment BasePose, ActorBoneTrack[] Tracks)
    {
        internal bool Keyed => !Sampled.IsEmpty;
        internal Quaternion EyeBasis(bool additive) =>
            additive && BasePose.Rotation is { } basis ? basis : Rest.Rotation!.Value;
    }

    private static (ActorBoneAdjustment Value, ActorBoneAdjustment BasePose) SampleFaceBoneTracks(
        ActorBoneTrack[] tracks, ActorBinding actor, IActorBoneDriver driver, ActorBoneId bone,
        ActorBoneAdjustment reference, float time)
    {
        (ActorBoneAdjustment Value, ActorBoneAdjustment BasePose) sample = default;
        foreach (var track in tracks)
        {
            if (track.Bone != bone && (!track.ContainsSourceRest ||
                !driver.TryReadRest(actor, track.Bone, out var match, out _) || match != bone)) continue;
            sample = SampleOrdinaryTrack(track, time, bone, reference, sample.Value, sample.BasePose);
        }
        return sample;
    }

    private FaceDraft? CurrentFaceDraft(TimelineActorEntity actor, BoneDraft? draft)
    {
        if (draft?.Face is not { } face ||
            boneDriver?.TryReadBoneRigIdentity(actor.Binding, face.Partial, out var rig) != true) return null;
        if (face.Rig != rig)
        {
            draft.Face = null;
            if (!draft.HasContent) boneDrafts.Remove(actor.Id);
            return null;
        }
        var playback = ActorAnimationPlaybackSample(actor);
        if (boneDriver != null && face.Additive == AdditiveBonePose && face.MatchesNativePose(actor.Binding, boneDriver, playback.Timeline, playback.Time)) return face;
        var refreshed = CaptureFaceDraft(actor);
        if (refreshed != null)
        {
            refreshed.CarryEditsFrom(face);
            draft.Face = refreshed;
            return refreshed;
        }
        draft.Face = null;
        if (!draft.HasContent) boneDrafts.Remove(actor.Id);
        return null;
    }

    public IReadOnlyList<ActorFaceOverride> ReadAuthoredFaceControls(TimelineActorEntity actor)
    {
        if (!ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Face) ||
            FindAuthoredPoseDraft(actor)?.Face is not { HasOverrides: true } face ||
            !TryReadEditableBoneRig(actor.Binding, face.Partial, out var rig) || rig != face.Rig) return [];
        return face.CopyOverrides();
    }

    internal bool CapturesKtisisFace(TimelineActorEntity actor) =>
        actorGazeDriver.IsExternalPoseActive && ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Face) &&
        SelectedActorWorkspaceEntry is { } selected && SameRoomModel(selected.Binding, actor.Binding);

    internal IReadOnlyList<ActorFaceOverride> ReadKtisisFace(TimelineActorEntity actor)
    {
        if (CaptureFaceDraft(actor) is not { } face) return [];
        return face.ReadControls().OrderBy(pair => pair.Key)
            .Select(pair => new ActorFaceOverride(pair.Key, pair.Value))
            .Where(value => value.IsValid()).ToArray();
    }

    internal Dictionary<ActorFaceControl, float> ReadSelectedFaceControls() =>
        TryGetEditableFace(out var face) ? face.ReadControls() : new();

    internal bool HasFaceControlPreview => SelectedActorWorkspaceEntry is { } actor &&
        CurrentFaceDraft(actor, SelectedBoneDraft)?.Pose.Count > 0;

    internal bool HasFaceControlOverride(ActorFaceControl control) => SelectedActorWorkspaceEntry is { } actor &&
        CurrentFaceDraft(actor, SelectedBoneDraft)?.HasOverride(control) == true;

    internal bool PreviewFaceControl(ActorFaceControl control, float amount, bool remember, ActorFaceControl? paired = null)
    {
        if (!float.IsFinite(amount) || !TryGetEditableFace(out var face)) return false;
        amount = Math.Clamp(amount, ActorFaceControls.Minimum(control), ActorFaceControls.Maximum(control));
        // Change a copy so the undo snapshot still contains the old slider values.
        var edited = face.Clone();
        bool changed = edited.Set(control, amount);
        if (paired is { } other) changed |= edited.Set(other, amount);
        if (!changed) return false;
        PublishFaceEdit(edited, remember);
        return true;
    }

    internal bool ResetFaceControl(ActorFaceControl control, bool remember, ActorFaceControl? paired = null)
    {
        if (!TryGetEditableFace(out var face)) return false;
        var edited = face.Clone();
        if (!edited.Reset(control, paired)) return false;
        PublishFaceEdit(edited, remember, pausePlayback: false);
        return true;
    }

    internal bool PreviewNeutralFace()
    {
        if (!TryGetEditableFace(out var face)) return false;
        var neutral = face.Clone();
        neutral.SetNeutral();
        PublishFaceEdit(neutral, remember: true);
        return true;
    }

    private bool TryGetEditableFace([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FaceDraft? face)
    {
        face = null;
        if (SelectedActorWorkspaceEntry is not { } actor ||
            (!IsBoneEditInGPose && !AllowWorldBonePreview) || appearanceDriver?.IsRedrawing(actor.Binding) == true) return false;
        face = CurrentFaceDraft(actor, SelectedBoneDraft) ?? CaptureFaceDraft(actor);
        return face != null;
    }

    private void PublishFaceEdit(FaceDraft face, bool remember, bool pausePlayback = true)
    {
        if (SelectedActorWorkspaceEntry is not { } actor) return;
        if (remember) BeginBoneDraftEdit();
        if (pausePlayback) PausePlaybackForPoseEdit();
        var draft = GetActorBoneDraft(actor, face.Pose.Keys.FirstOrDefault(), updateFocus: false);
        draft.Face = face.Pose.Count == 0 ? null : face;
        // A new slider edit owns its controlled channels. Preserve any other
        // manual channels and leave previously recorded timeline keys intact.
        foreach (var (bone, edit) in face.Pose)
        {
            if (!draft.Values.TryGetValue(bone, out var manual) || manual.Rig != face.Rig) continue;
            var untouched = new ActorBoneAdjustment(edit.Position.HasValue ? null : manual.Value.Position,
                edit.Rotation.HasValue ? null : manual.Value.Rotation, edit.Scale.HasValue ? null : manual.Value.Scale);
            if (untouched.IsEmpty) draft.Remove(bone);
            else draft.SetValue(bone, untouched, manual.Rig, merge: false, manual.BasePose, manual.Authored.ForChannels(untouched));
        }
        if (!draft.HasContent) boneDrafts.Remove(actor.Id);
        PublishBonePreview();
    }

    private FaceDraft? CaptureFaceDraft(TimelineActorEntity actor)
    {
        if (boneDriver == null) return null;
        var actorBinding = actor.Binding;
        var actorBones = boneDriver.ListBones(actorBinding);
        var bindings = ActorFaceControls.Bind(actorBones);
        if (bindings.Length == 0) return null;
        int partial = bindings[0].Bone.Partial;
        if (!boneDriver.TryReadBoneRigIdentity(actorBinding, partial, out var rig)) return null;
        var expressions = boneDriver.TryReadFaceExpressionRace(actorBinding, out var raceSexId, out var faceId)
            ? ActorFaceControls.BindExpressions(actorBones, partial, raceSexId, faceId) : [];
        var playback = ActorAnimationPlaybackSample(actor);
        var tracksByName = playback.Timeline.BoneTracks.Where(track => ActorBoneLanes.For(track) == ActorBoneLanes.Face)
            .ToLookup(track => (track.Bone.Name, track.Bone.Slot));
        var bones = new Dictionary<ActorBoneId, FaceBoneState>();
        foreach (var bone in bindings.Select(binding => binding.Bone)
            .Concat(expressions.Select(binding => binding.Bone)).Distinct())
        {
            var rest = ReadRest(bone);
            if (rest is not { Position: not null, Rotation: not null } reference ||
                !TryReadSelectedActorBoneUnmodified(actorBinding, bone, out var value) || !TryNormalizeBoneAdjustment(value, out value)) continue;
            var tracks = tracksByName[(bone.Name, bone.Slot)].ToArray();
            var sampled = SampleFaceBoneTracks(tracks, actorBinding, boneDriver, bone, reference, playback.Time);
            var native = reference.Overlay(value);
            bones.TryAdd(bone, new(reference, native, native.Overlay(sampled.Value), sampled.Value, sampled.BasePose, tracks));
        }
        bindings = bindings.Where(binding => bones.ContainsKey(binding.Bone)).ToArray();
        expressions = expressions.Where(binding => bones.ContainsKey(binding.Bone)).ToArray();
        if (bindings.Length == 0) return null;
        float span = .06f;
        var left = ReadRest(new("j_f_eye_l", partial, ActorBoneSlot.Character))?.Position;
        var right = ReadRest(new("j_f_eye_r", partial, ActorBoneSlot.Character))?.Position;
        if (left.HasValue && right.HasValue)
            span = Math.Clamp(Vector3.Distance(left.Value, right.Value), .02f, .22f);
        var observations = bones.ToDictionary(item => item.Key,
            item => ActorFaceControls.MeasurePose(item.Value.Rest, item.Value.Original, span));
        foreach (var binding in bindings.Where(binding => ActorFaceControls.IsEyeball(binding.Control)))
        {
            var state = bones[binding.Bone];
            var eye = ActorFaceControls.MeasureEyeball(state.Rest.Rotation!.Value, state.Native.Rotation!.Value);
            if (state.Sampled.Rotation is { } authored)
                eye += ActorFaceControls.MeasureEyeball(state.EyeBasis(AdditiveBonePose), authored);
            observations[binding.Bone] = new(eye, 0, 0);
        }
        foreach (var binding in bindings)
            if (ActorFaceControls.IsEyelid(binding.Control) && !bones[binding.Bone].Keyed)
                observations[binding.Bone] = Vector4.Zero;
        var measured = ActorFaceControls.MeasureControls(bindings, observations);
        var expressionWeights = MeasureFaceExpressions(bindings, expressions, bones, measured, span);
        foreach (var (control, amount) in expressionWeights) measured[control] = amount;
        if (!boneDriver.TryReadBoneRigIdentity(actorBinding, partial, out var current) || current != rig) return null;
        var sources = playback.Timeline.BoneTracks.Where(t => ActorBoneLanes.For(t) == ActorBoneLanes.Face)
            .Select(t => (t, t.MutationVersion)).ToArray();
        return new(bindings, expressions, bones, measured, span, rig, sources, playback.Time, AdditiveBonePose);

        ActorBoneAdjustment? ReadRest(ActorBoneId bone) =>
            boneDriver.TryReadRest(actorBinding, bone, out _, out var rest) ? rest : null;
    }

    private static Dictionary<ActorFaceControl, float> MeasureFaceExpressions(ActorFaceBinding[] controls,
        ActorFaceExpressionBinding[] expressions, IReadOnlyDictionary<ActorBoneId, FaceBoneState> bones,
        IReadOnlyDictionary<ActorFaceControl, float> measuredControls, float eyeSpan)
    {
        var residuals = new Dictionary<ActorBoneId, FaceExpressionVector>();
        foreach (var bone in expressions.Select(binding => binding.Bone).Distinct())
        {
            var state = bones[bone];
            var relativeRotation = Quaternion.Normalize(Quaternion.Inverse(state.Rest.Rotation!.Value) * state.Original.Rotation!.Value);
            var relativeScale = state.Original.Scale!.Value / state.Rest.Scale!.Value;
            residuals[bone] = new(state.Original.Position!.Value - state.Rest.Position!.Value,
                RotationLog(relativeRotation), relativeScale - Vector3.One);
        }
        foreach (var binding in controls)
        {
            if (!residuals.ContainsKey(binding.Bone)) continue;
            var basis = new FaceExpressionVector(binding.Offset * eyeSpan,
                new(0, 0, binding.Pitch), Vector3.Zero);
            residuals[binding.Bone] -= basis * measuredControls.GetValueOrDefault(binding.Control);
        }

        var groups = expressions.GroupBy(binding => binding.Control).ToArray();
        var amounts = groups.ToDictionary(group => group.Key, _ => 0f);
        for (int iteration = 0; iteration < 32; iteration++)
        {
            foreach (var group in groups)
            {
                float available = 0, basisLength = 0;
                foreach (var binding in group)
                {
                    var basis = ExpressionBasis(binding);
                    available += residuals[binding.Bone].Dot(basis);
                    basisLength += basis.LengthSquared;
                }
                if (basisLength <= 1e-12f) continue;
                float previous = amounts[group.Key];
                float next = Math.Clamp(previous + available / basisLength, 0,
                    ActorFaceControls.Maximum(group.Key));
                amounts[group.Key] = next;
                foreach (var binding in group)
                    residuals[binding.Bone] -= ExpressionBasis(binding) * (next - previous);
            }
        }
        return amounts;
    }

    private static FaceExpressionVector ExpressionBasis(ActorFaceExpressionBinding binding) =>
        new(binding.Position, RotationLog(binding.Rotation), binding.Scale - Vector3.One);

    private static Vector3 RotationLog(Quaternion rotation)
    {
        if (rotation.W < 0) rotation = new(-rotation.X, -rotation.Y, -rotation.Z, -rotation.W);
        float sine = MathF.Sqrt(rotation.X * rotation.X + rotation.Y * rotation.Y + rotation.Z * rotation.Z);
        if (sine < 1e-8f) return Vector3.Zero;
        float angle = 2 * MathF.Atan2(sine, Math.Clamp(rotation.W, -1f, 1f));
        return new Vector3(rotation.X, rotation.Y, rotation.Z) * (angle / sine);
    }

    internal void ClearFaceControlPreview()
    {
        if (SelectedActorWorkspaceEntry is not { } actor || SelectedBoneDraft is not { Face: not null } draft) return;
        BeginBoneDraftEdit();
        draft.Face = null;
        if (!draft.HasContent) boneDrafts.Remove(actor.Id);
        PublishBonePreview();
    }

    internal bool AddSelectedFaceControlKeys(KeyframeInterpolationMode interpolation, float? directorTime = null)
    {
        if (SelectedActorWorkspaceEntry is not { } actor ||
            (!IsBoneEditInGPose && !AllowWorldBonePreview) || appearanceDriver?.IsRedrawing(actor.Binding) == true)
            return false;
        var face = CurrentFaceDraft(actor, SelectedBoneDraft) ?? CaptureFaceDraft(actor);
        var pose = face?.BuildPose(includeUntouched: true) ?? new Dictionary<ActorBoneId, ActorBoneAdjustment>();
        var bases = pose.ToDictionary(pair => pair.Key, pair => face!.BasePose(pair.Key).ForChannels(pair.Value));
        if (SelectedBoneDraft is { } draft)
        {
            foreach (var (bone, edit) in CurrentManualEdits(actor.Binding, draft.Values))
            {
                if (ActorBoneLanes.For(bone) != ActorBoneLanes.Face) continue;
                pose[bone] = pose.GetValueOrDefault(bone).Overlay(edit.Value);
                bases[bone] = bases.GetValueOrDefault(bone).Overlay(edit.BasePose.ForChannels(edit.Value));
            }
        }
        return AddActorBoneKeyGroup(pose, interpolation, RetargetNewBoneKeys,
            directorTime is { } at ? ActorAnimationTimelineTimeFromDirector(at) : null, commitFace: face != null, bakedBases: bases);
    }
}
