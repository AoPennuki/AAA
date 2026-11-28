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
    private readonly record struct BodyIkDrag(BodyEffector Effector, Vector3 Requested, float Error, BodyIkStatus Status);

    private sealed class BodyIkDraft(BodyIkRig rig)
    {
        // Raw local transforms at the last successful solve, before any AAA channels.
        public BodyIkRig Rig { get; set; } = rig;
        public ActorBoneRigIdentity NativeIdentity => Rig.Identity;
        // Each successful edit replaces this snapshot. The render frame and an undo snapshot
        // can therefore identify the same pins even when a proposed FK edit rolls back.
        public IReadOnlyDictionary<BodyEffector, BodyIkTarget> Targets { get; set; } = new Dictionary<BodyEffector, BodyIkTarget>();
        public IReadOnlyDictionary<BodyEffector, Vector3> AuthoredPositions { get; set; } = new Dictionary<BodyEffector, Vector3>();
        public Dictionary<ActorBoneId, ActorBoneAdjustment> Solution { get; set; } = new();
        public BodyIkConstraintMode ConstraintMode { get; set; }
        public BodyIkDrag? Drag { get; set; }
        public BodyEffector? TemporaryTarget { get; set; }
        public float FollowError { get; set; }
        public BodyIkStatus Status { get; set; } = BodyIkStatus.Solved;

        public BodyIkDraft Clone() => new(Rig)
        {
            Targets = Targets,
            AuthoredPositions = AuthoredPositions,
            Solution = new(Solution),
            ConstraintMode = ConstraintMode,
            Drag = Drag,
            TemporaryTarget = TemporaryTarget,
            FollowError = FollowError,
            Status = Status,
        };
    }

    internal float BodyIkFollowThreshold { get; private set; } = ActorFullBodyIk.DefaultFollowThreshold;
    private BodyIkConstraintMode defaultBodyIkConstraintMode = BodyIkConstraintMode.Default;
    internal BodyIkConstraintMode SelectedBodyIkConstraintMode =>
        SelectedBoneDraft?.Body?.ConstraintMode ?? SelectedActorWorkspaceEntry?.PoseConstraintMode ?? defaultBodyIkConstraintMode;
    internal BodyIkFkEditMode SelectedBodyIkFkEditMode { get; private set; } = BodyIkFkEditMode.ReleaseAffectedTargets;

    internal void SetBodyIkFkEditMode(BodyIkFkEditMode mode)
    {
        if (Enum.IsDefined(mode)) SelectedBodyIkFkEditMode = mode;
    }

    internal bool SetBodyIkFollowThreshold(float threshold)
    {
        if (!float.IsFinite(threshold)) return false;
        if (threshold == BodyIkFollowThreshold) return true;
        if (SelectedBoneDraft?.Body?.Drag is { } drag)
        {
            if (!EditBodyTargets([drag.Effector], remove: false, drag.Requested, remember: false, deferPreview: true,
                    followThreshold: threshold)) return false;
            PausePlaybackForPoseEdit();
        }
        BodyIkFollowThreshold = threshold;
        if (boneDrafts.Values.Any(draft => draft.Body != null)) PublishBonePreview();
        return true;
    }

    internal bool SetBodyIkConstraintMode(BodyIkConstraintMode mode)
    {
        if (!Enum.IsDefined(mode)) return false;
        if (SelectedActorWorkspaceEntry is not { } actor)
        {
            defaultBodyIkConstraintMode = mode;
            return true;
        }
        if (mode == SelectedBodyIkConstraintMode) return true;
        if (SelectedBoneDraft?.Body is not { Targets.Count: > 0 } body)
        {
            BeginBoneDraftEdit();
            actor.PoseConstraintMode = mode;
            return true;
        }
        if (ReadIkReference(body) is not { } reference || !ActorFullBodyIk.IsValidRig(reference)) return false;
        Dictionary<ActorBoneId, ActorBoneAdjustment> solution;
        float error;
        // Widening limits keeps a visible pose which already satisfies its pins. Starting over
        // from the base animation can choose a different bend or lose an already reachable pose.
        if (mode <= body.ConstraintMode || !TryMatchVisiblePins(body, reference, out solution, out error))
        {
            var rig = RigWithFkDraft(reference);
            if (!ActorFullBodyIk.TrySolve(rig, body.Targets, out solution, out error, out var status,
                    BodyIkFollowThreshold, constraintMode: mode) || status != BodyIkStatus.Solved) return false;
        }
        BeginBoneDraftEdit();
        body.Rig = reference;
        body.ConstraintMode = mode;
        // Until the next render callback, corrections from the prior limits belong to the old snapshot.
        body.Targets = new Dictionary<BodyEffector, BodyIkTarget>(body.Targets);
        body.Solution = solution;
        body.FollowError = error;
        body.Status = BodyIkStatus.Solved;
        body.Drag = null;
        actor.PoseConstraintMode = mode;
        PublishBonePreview();
        return true;
    }

    private bool TryMatchVisiblePins(BodyIkDraft body, BodyIkRig reference,
        out Dictionary<ActorBoneId, ActorBoneAdjustment> solution, out float error,
        (BodyEffector Effector, Vector3 Destination)? unchangedDrag = null)
    {
        solution = new();
        error = 0;
        var frame = CurrentPinFrame(body);
        var visible = RigWithFkDraft(reference, includeSolution: true, frame);
        if (!ActorFullBodyIk.IsValidRig(visible)) return false;
        var points = ActorFullBodyIk.RestTargets(visible, solution);
        if (unchangedDrag is { } drag &&
            (!points.TryGetValue(drag.Effector, out var draggedPoint) ||
             Vector3.DistanceSquared(draggedPoint.Position, drag.Destination) > 1e-8f)) return false;
        foreach (var (effector, pin) in body.Targets)
        {
            if (!points.TryGetValue(effector, out var point)) return false;
            error = Math.Max(error, Vector3.Distance(point.Position, pin.Position));
            if (!(error <= ActorFullBodyIk.DragTolerance)) return false;
            var bone = visible.Joints[visible.Effectors[effector]].Bone;
            if (1f - MathF.Abs(Quaternion.Dot(point.Rotation, pin.Rotation)) > 1e-6f &&
                !body.Targets.Keys.Any(other => other != effector && IsInChain(visible, other, bone))) return false;
        }
        foreach (var joint in visible.Joints)
        {
            var owned = body.Solution.GetValueOrDefault(joint.Bone).Overlay(frame?.Corrections.GetValueOrDefault(joint.Bone) ?? default);
            if (!owned.IsEmpty)
                solution[joint.Bone] = new ActorBoneAdjustment(joint.Position, joint.Rotation, joint.Scale).ForChannels(owned);
        }
        return true;
    }

    internal IReadOnlyDictionary<BodyEffector, BodyIkTarget>? SelectedBodyIkTargets
    {
        get
        {
            var draft = SelectedBoneDraft;
            if (draft?.Body != null && SelectedActorWorkspaceEntry is { } actor) CurrentBodyDraft(actor, draft, out _);
            return draft?.Body?.Targets;
        }
    }
    private BodyIkFrame? CurrentPinFrame(BodyIkDraft body) => SelectedActorWorkspaceEntry is { } actor
        ? boneDriver?.ReadBodyIkFrame(actor.Binding, body.Rig, body.Targets) : null;
    internal float SelectedBodyIkError => SelectedBoneDraft?.Body is { } body
        ? Math.Max(Math.Max(body.Drag?.Error ?? 0, body.FollowError), CurrentPinFrame(body)?.Error ?? 0) : 0;
    internal BodyIkStatus SelectedBodyIkStatus
    {
        get
        {
            if (SelectedBoneDraft?.Body is not { } body) return BodyIkStatus.Solved;
            if (CurrentPinFrame(body) is { Status: not BodyIkStatus.Solved } frame) return frame.Status;
            return body.Status != BodyIkStatus.Solved ? body.Status : body.Drag?.Status ?? BodyIkStatus.Solved;
        }
    }

    internal bool TryGetBodyEffectorBone(BodyEffector effector, out ActorBoneId bone)
    {
        var rig = ReadSelectedBodyRig();
        bone = default;
        if (rig == null || !rig.Effectors.TryGetValue(effector, out int index)) return false;
        bone = rig.Joints[index].Bone;
        return true;
    }

    internal BodyIkRig? ReadSelectedBodyRig()
    {
        if (SelectedActorWorkspaceEntry is not { } actor) return null;
        var draft = SelectedBoneDraft;
        var body = CurrentBodyDraft(actor, draft, out var transform);
        if (body != null) return body.Rig with { ModelToWorld = transform };
        return draft?.Body == null ? boneDriver?.ReadBodyIkRig(actor.Binding) : null;
    }

    private BodyIkDraft? CurrentBodyDraft(TimelineActorEntity actor, BoneDraft? draft, out Matrix4x4 transform)
    {
        transform = default;
        if (draft?.Body is not { } body || boneDriver == null) return null;
        if (boneDriver.TryReadBodyIkTransform(actor.Binding, body.Rig, out transform)) return body;
        // An absent pose can be temporary. Discard the draft only once a
        // different native rig is available for the same actor.
        if (boneDriver.TryReadBoneRigIdentity(actor.Binding, 0, out var current) &&
            current != default && (current != body.NativeIdentity || body.Rig.NativeLayout is { } layout &&
                boneDriver.ReadBodyIkBaseRig(actor.Binding)?.NativeLayout is { } live && !layout.SameInstance(live)))
        {
            draft.Body = null;
            if (!draft.HasContent) boneDrafts.Remove(actor.Id);
        }
        return null;
    }

    internal Quaternion? ReadSelectedPoseRotation(ActorBoneId bone, ActorBoneRigIdentity rig) =>
        ReadSelectedPoseTransform(bone, rig)?.Rotation;

    internal ActorBoneAdjustment? ReadSelectedPoseTransform(ActorBoneId bone, ActorBoneRigIdentity rig)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || boneDriver == null) return null;
        if (!boneDriver.TryRead(actor.Binding, bone, out var live)) live = default;
        var draft = ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.For(bone)) ? SelectedBoneDraft : null;
        if (draft == null || !TryReadEditableBoneRig(actor.Binding, bone.Partial, out var current) || current != rig)
            return live.IsEmpty ? null : live;
        ActorBoneAdjustment authored = default, reference = default;
        if (draft.Values.TryGetValue(bone, out var edit) && edit.Rig == rig)
        {
            authored = edit.Value;
            reference = edit.BasePose;
        }
        var body = draft.Body?.NativeIdentity == rig ? draft.Body : null;
        if (body != null && body.Solution.TryGetValue(bone, out var solved))
        {
            var joint = body.Rig.Joints.First(joint => joint.Bone == bone);
            authored = authored.Overlay(solved);
            reference = reference.Overlay(new ActorBoneAdjustment(joint.Position, joint.Rotation, joint.Scale).ForChannels(solved));
        }
        if (!authored.IsEmpty)
        {
            var preview = boneDriver.MatchPreviewForEditing(new(actor.Binding, bone, authored, rig, reference, AdditiveBonePose));
            var value = preview.Value;
            if (preview.Additive && boneDriver.TryReadUnmodified(actor.Binding, bone, out var native))
            {
                reference = preview.BasePose ?? default;
                if (!value.Without(reference).IsEmpty && boneDriver.TryReadRest(actor.Binding, bone, out _, out var rest))
                    reference = rest.Overlay(reference);
                value = value.Overlay(BrioActorBoneDriver.ApplyRelativePose(native, value, native.Overlay(reference)));
            }
            live = live.Overlay(value);
        }
        if (body != null && CurrentPinFrame(body) is { } frame && frame.Corrections.TryGetValue(bone, out var correction))
            live = live.Overlay(correction);
        return live.IsEmpty ? null : live;
    }

    internal bool ReadSelectedBodyTarget(ActorBoneId bone, BodyEffector effector, out Vector3 position)
    {
        position = default;
        if (ReadSelectedBodyRig() is not { } rig || !Matrix4x4.Invert(rig.ModelToWorld, out var inverse) ||
            !rig.Effectors.TryGetValue(effector, out int index)) return false;
        var canonical = rig.Joints[index].Bone;
        if (SelectedActorWorkspaceEntry is { } actor && ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Body) &&
            SelectedBodyIkTargets?.TryGetValue(effector, out var target) == true)
        {
            if (!TryReadEffectorOffset(bone, canonical, inverse, out var offset)) return false;
            position = target.Position - offset;
            return ActorFullBodyIk.IsFinite(position);
        }
        return TryReadBonePosition(bone, inverse, out position);
    }

    internal bool PreviewFullBodyTarget(ActorBoneId end, Vector3 position, bool remember = false, bool actorSpace = false) =>
        MoveBodyTarget(end, position, remember, actorSpace, deferPreview: false);

    private bool MoveBodyTarget(ActorBoneId end, Vector3 position, bool remember, bool actorSpace, bool deferPreview,
        bool temporaryNonLimb = false)
    {
        if (!ActorFullBodyIk.TryEffector(end, out var effector) || !ActorFullBodyIk.IsFinite(position) ||
            ReadSelectedBodyRig() is not { } rig || !rig.Effectors.TryGetValue(effector, out int index) ||
            !Matrix4x4.Invert(rig.ModelToWorld, out var inverse)) return false;
        if (!actorSpace) position = Vector3.Transform(position, inverse);
        if (!TryReadEffectorOffset(end, rig.Joints[index].Bone, inverse, out var offset)) return false;
        return EditBodyTargets([effector], remove: false, position + offset, remember, deferPreview: deferPreview,
            temporaryNonLimb: temporaryNonLimb && !effector.IsLimb);
    }

    internal bool PreviewBodyGizmoEdit(ActorBoneId bone, Vector3? actorPosition, Quaternion? localRotation,
        ActorBoneRigIdentity? expectedRig, bool remember)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || !TryReadSelectedBoneRig(bone, out var rig) ||
            expectedRig.HasValue && expectedRig != rig) return false;
        if (actorPosition is not { } position)
            return localRotation.HasValue && PreviewSelectedActorBone(bone, new(null, localRotation, null), true, rig, remember);
        if (localRotation == null)
            return MoveBodyTarget(bone, position, remember, actorSpace: true, deferPreview: false,
                temporaryNonLimb: true);

        return TryCommitBoneDraft(actor, remember, () =>
            MoveBodyTarget(bone, position, remember: false, actorSpace: true, deferPreview: true,
                temporaryNonLimb: true) &&
            ApplyManualBoneEdit(actor, bone, new(null, localRotation, null), true, rig, sameIkGesture: true), pause: true);
    }

    internal readonly record struct LimbIkEdit(ActorBoneId Bone, ActorBoneRigIdentity Rig, bool UsesBody, BodyIkStatus Status, float Error);

    internal LimbIkEdit? ReadSelectedLimbEdit(ActorBoneId bone) => SelectedBoneDraft?.LimbEdit is { } edit && edit.Bone == bone &&
        TryReadSelectedBoneRig(bone, out var current) && current == edit.Rig ? edit : null;

    internal bool PreviewLimbIkTarget(ActorBoneId bone, ActorBoneIkChain chain, Vector3 worldTarget,
        ActorBoneRigIdentity? expectedRig, bool remember)
    {
        if (chain.End.Bone != bone || SelectedActorWorkspaceEntry is not { } actor ||
            !TryReadSelectedBoneRig(bone, out var rig) || expectedRig.HasValue && expectedRig != rig) return false;
        var draft = SelectedBoneDraft;
        var active = CurrentBodyDraft(actor, draft, out _);
        if (draft?.Body != null && active == null) return false;
        bool supported = ActorFullBodyIk.TryEffector(bone, out var effector) && active?.Rig.Effectors.ContainsKey(effector) == true;
        bool pinned = supported && active!.Targets.ContainsKey(effector);
        bool constrained = SelectedBodyIkFkEditMode == BodyIkFkEditMode.KeepTargetsConstrained;
        bool shared = supported && active!.Targets.Keys.Any(pin => IsInChain(active.Rig, pin, chain.Upper.Bone) ||
            IsInChain(active.Rig, pin, chain.Middle.Bone) || IsInChain(active.Rig, pin, chain.End.Bone) ||
            chain.BodyJoint is { } parent && IsInChain(active.Rig, pin, parent.Bone));
        // With no other contact to preserve, use the same limb solver for the first free drag and its updates.
        bool lastPinToRelease = !constrained && pinned && active!.Targets.Count == 1;
        if (!supported || lastPinToRelease || !constrained && !pinned && !shared)
        {
            if (!ActorBoneIk.TrySolve(chain, worldTarget, out var edits, out float gap)) return false;
            bool keyBody = lastPinToRelease || ReadSelectedLimbEdit(bone)?.UsesBody == true;
            return TryCommitBoneDraft(actor, remember, () =>
            {
                if (!ApplyManualBoneChain(actor, bone, edits, rig)) return false;
                SelectedBoneDraft!.AuthoredLimbTargets[bone] = (rig, Vector3.Transform(worldTarget, chain.WorldToModel));
                SelectedBoneDraft!.LimbEdit = new(bone, rig, keyBody, gap > .0001f ? BodyIkStatus.TargetLimited : BodyIkStatus.Solved, gap);
                return true;
            }, pause: true);
        }
        return TryCommitBoneDraft(actor, remember, () =>
        {
            if (!MoveBodyTarget(bone, worldTarget, remember: false, actorSpace: false, deferPreview: true) ||
                SelectedBoneDraft?.Body is not { } body) return false;
            var status = body.Drag?.Status ?? body.Status;
            float error = body.Drag?.Error ?? body.FollowError;
            var target = body.AuthoredPositions.GetValueOrDefault(effector);
            // Only the edited endpoint takes part in the IK-to-FK handoff. Other contacts keep their original targets.
            if (!(pinned && constrained) && !EditBodyTargets([effector], remove: true, null, remember: false, deferPreview: true))
                return false;
            var committed = GetActorBoneDraft(actor, bone);
            committed.LimbEdit = new(bone, rig, true, status, error);
            if (!(pinned && constrained) && body.Rig.Effectors.TryGetValue(effector, out int index))
                committed.AuthoredLimbTargets[body.Rig.Joints[index].Bone] = (rig, target);
            return true;
        }, pause: true);
    }

    private bool TryReadBonePosition(ActorBoneId bone, Matrix4x4 worldToActor, out Vector3 position)
    {
        position = default;
        if (!ReadSelectedActorBoneOverlay(bone, null, out var selected) || selected is not { } frame) return false;
        position = Vector3.Transform(frame.Local.Position ?? Vector3.Zero, frame.ParentToWorld * worldToActor);
        return ActorFullBodyIk.IsFinite(position);
    }

    private bool TryReadEffectorOffset(ActorBoneId bone, ActorBoneId canonical, Matrix4x4 worldToActor, out Vector3 offset)
    {
        offset = default;
        if (bone == canonical) return true;
        if (!TryReadBonePosition(bone, worldToActor, out var selected) ||
            !TryReadBonePosition(canonical, worldToActor, out var target)) return false;
        offset = target - selected;
        return true;
    }

    internal float ReadKneeBend(BodyEffector foot) =>
        SelectedBodyIkTargets?.GetValueOrDefault(foot).KneeBendDegrees ?? 0;

    internal float ReadElbowBend(BodyEffector hand) =>
        SelectedBodyIkTargets?.GetValueOrDefault(hand).ElbowBendDegrees ?? 0;

    internal bool SetKneeBend(BodyEffector foot, float degrees, bool remember) =>
        foot.IsFoot && float.IsFinite(degrees) &&
        EditBodyTargets([foot], remove: false, null, remember, kneeBend: System.Math.Clamp(degrees, -60f, 60f));

    internal bool SetElbowBend(BodyEffector hand, float degrees, bool remember) =>
        hand.IsArm && float.IsFinite(degrees) &&
        EditBodyTargets([hand], remove: false, null, remember, elbowBend: System.Math.Clamp(degrees, -180f, 180f));

    internal bool IsBodyTargetExplicitlyPinned(BodyEffector effector) =>
        SelectedBodyIkTargets?.ContainsKey(effector) == true && SelectedBoneDraft?.Body?.TemporaryTarget != effector;

    internal bool PinBodyTarget(BodyEffector effector)
    {
        if (SelectedBoneDraft?.Body is not { } body || body.TemporaryTarget != effector)
            return EditBodyTargets([effector], remove: false, null, remember: true);
        BeginBoneDraftEdit();
        body.TemporaryTarget = null;
        return true;
    }

    private void FinishTemporaryBodyTarget(BoneDraft draft, ActorBoneId nextBone)
    {
        if (draft.Body is not { TemporaryTarget: { } temporary } body ||
            ActorFullBodyIk.TryEffector(nextBone, out var nextEffector) && nextEffector == temporary)
            return;

        // Bake the visible channels while removing only the temporary contact.
        // The remaining pin positions and orientations keep their exact values.
        var frame = CurrentPinFrame(body);
        foreach (var joint in body.Rig.Joints)
        {
            var value = body.Solution.GetValueOrDefault(joint.Bone)
                .Overlay(frame?.Corrections.GetValueOrDefault(joint.Bone) ?? default);
            if (!value.IsEmpty)
                draft.SetValue(joint.Bone, value, body.NativeIdentity, merge: true,
                    new(joint.Position, joint.Rotation, joint.Scale));
        }
        var targets = new Dictionary<BodyEffector, BodyIkTarget>(body.Targets);
        targets.Remove(temporary);
        body.Targets = targets;
        var authored = new Dictionary<BodyEffector, Vector3>(body.AuthoredPositions);
        if (authored.Remove(temporary, out var requested) && body.Rig.Effectors.TryGetValue(temporary, out int index))
            draft.AuthoredLimbTargets[body.Rig.Joints[index].Bone] = (body.NativeIdentity, requested);
        body.AuthoredPositions = authored;
        body.TemporaryTarget = null;
        body.Drag = null;
        body.Solution = new();
        body.FollowError = 0;
        body.Status = BodyIkStatus.Solved;
        if (targets.Count == 0) draft.Body = null;
        PublishBonePreview();
    }

    internal bool PinBothFeet() => EditBodyTargets([BodyEffector.LeftFoot, BodyEffector.RightFoot], remove: false, null, remember: true);

    internal bool ReleaseBodyTarget(BodyEffector effector, bool remember = true) =>
        EditBodyTargets([effector], remove: true, null, remember);

    internal bool ReleaseAllBodyTargets()
    {
        if (SelectedBoneDraft?.Body?.Targets is not { } targets) return false;
        return EditBodyTargets(targets.Keys.ToArray(), remove: true, null, remember: true);
    }

    internal bool ReleaseBodyTargetsForJoint(ActorBoneId bone, bool deferPreview = false)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || SelectedBoneDraft?.Body is not { } body) return true;
        var rig = body.Rig;
        var affected = body.Targets.Keys.Where(effector => IsInChain(rig, effector, bone)).ToArray();
        if (affected.Length == 0) return true;
        if (CurrentBodyDraft(actor, SelectedBoneDraft, out _) == null) return false;
        return EditBodyTargets(affected, remove: true, null, remember: false, deferPreview: deferPreview);
    }

    private static bool IsInChain(BodyIkRig rig, BodyEffector effector, ActorBoneId bone)
    {
        for (int joint = rig.Effectors[effector]; joint >= 0; joint = rig.Joints[joint].Parent)
            if (rig.Joints[joint].Bone == bone) return true;
        return false;
    }

    private static bool SamePinChain(BodyIkRig rig, BodyEffector first, BodyEffector second) =>
        rig.Effectors.TryGetValue(first, out int a) && rig.Effectors.TryGetValue(second, out int b) &&
        (IsInChain(rig, first, rig.Joints[b].Bone) || IsInChain(rig, second, rig.Joints[a].Bone));

    private BodyIkRig? ReadIkReference(BodyIkDraft? previous)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || boneDriver == null) return null;
        BodyIkRig? native;
        try { native = boneDriver.ReadBodyIkBaseRig(actor.Binding); }
        catch (InvalidOperationException ex)
        {
            log.Warning(ex, "Could not read the body IK pose for actor {Role}.", actor.Id);
            return null;
        }
        if (native == null) return null;
        if (previous != null && (previous.NativeIdentity != native.Identity ||
            previous.Rig.Joints.Length != native.Joints.Length || previous.Rig.NativeLayout is { } layout &&
            !layout.SameInstance(native.NativeLayout))) return null;
        return native with { ModelToWorld = previous?.Rig.ModelToWorld ?? Matrix4x4.Identity };
    }

    private BodyIkRig RigWithFkDraft(BodyIkRig rig, bool includeSolution = false, BodyIkFrame? frame = null)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || boneDriver == null) return rig;
        var preview = new List<ActorBonePreview>();
        AppendActorBonePreview(actor, preview, ikInput: true, includeSolution: includeSolution);
        if (preview.Count == 0 && frame?.Corrections.Count is null or 0) return rig;

        var byBone = preview.ToDictionary(edit => edit.Bone);
        var identity = rig.Identity;
        var joints = (BodyIkJoint[])rig.Joints.Clone();
        for (int i = 0; i < joints.Length; i++)
        {
            var joint = joints[i];
            byBone.TryGetValue(joint.Bone, out var edit);
            if (edit.Rig is { } owner && owner != identity) continue;
            var evaluated = edit.Value;
            if (edit.Additive)
            {
                var native = new ActorBoneAdjustment(joint.Position, joint.Rotation, joint.Scale);
                var authored = edit.Value.Without(edit.RenderedChannels);
                var reference = edit.BasePose ?? default;
                if (!authored.Without(reference).IsEmpty &&
                    boneDriver.TryReadRest(actor.Binding, joint.Bone, out _, out var rest))
                    reference = rest.Overlay(reference);
                evaluated = BrioActorBoneDriver.ApplyRelativePose(native, authored, native.Overlay(reference))
                    .Overlay(edit.RenderedChannels);
            }
            if (frame != null && frame.Corrections.TryGetValue(joint.Bone, out var correction))
                evaluated = evaluated.Overlay(correction);
            joints[i] = joint with
            {
                Position = evaluated.Position ?? joint.Position,
                Rotation = evaluated.Rotation ?? joint.Rotation,
                Scale = evaluated.Scale ?? joint.Scale,
            };
        }
        return rig with { Joints = joints };
    }

    private readonly record struct FkJointEdit(ActorBoneId Bone, ActorBoneAdjustment Channels, Quaternion? PreviousRotation = null);

    // Unit quaternion components retain small angle differences even when their float dot product rounds to one.
    internal static bool FkRotationsMatch(Quaternion a, Quaternion b) =>
        MathF.Min((a - b).LengthSquared(), (a + b).LengthSquared()) <= 1e-10f;

    private FkJointEdit CaptureFkJointEdit(ActorBoneId bone, ActorBoneAdjustment channels, ActorBoneRigIdentity rig)
    {
        if (channels.Rotation.HasValue && SelectedBodyIkFkEditMode == BodyIkFkEditMode.KeepTargetsConstrained &&
            SelectedBoneDraft?.Body is { Targets.Count: > 0 } body && body.NativeIdentity == rig &&
            (body.Solution.ContainsKey(bone) || body.Targets.Keys.Any(target => IsInChain(body.Rig, target, bone))))
            return new(bone, channels, ReadSelectedPoseRotation(bone, rig));
        return new(bone, channels);
    }

    private bool RefreshBodyIkFromManualDraft(BoneDraft draft, IReadOnlyCollection<FkJointEdit> edits, bool sameIkGesture = false)
    {
        if (draft.Body is not { Targets.Count: > 0 } body) return true;
        if (!edits.Any(edit => body.Solution.ContainsKey(edit.Bone) ||
            body.Targets.Keys.Any(target => IsInChain(body.Rig, target, edit.Bone)))) return true;
        if (ReadIkReference(body) is not { } reference) return false;
        var rig = RigWithFkDraft(reference);
        var targets = new Dictionary<BodyEffector, BodyIkTarget>(body.Targets);
        if (!ActorFullBodyIk.TrySolve(rig, targets, out var solution, out float error, out var status,
                BodyIkFollowThreshold, constraintMode: body.ConstraintMode)) return false;
        // A pin stores its orientation in actor space. Match a rotated wrist to the
        // solved forearm (including shoulder and clavicle rotations) before committing.
        var rotatedPins = new List<BodyEffector>();
        foreach (var (bone, channels, _) in edits)
            if (channels.Rotation.HasValue && ActorFullBodyIk.TryEffector(bone, out var effector) && targets.ContainsKey(effector) &&
                rig.Effectors.TryGetValue(effector, out int index) && rig.Joints[index].Bone == bone)
                rotatedPins.Add(effector);
        if (rotatedPins.Count != 0)
        {
            var matched = new Dictionary<ActorBoneId, ActorBoneAdjustment>(solution);
            foreach (var effector in rotatedPins)
            {
                var joint = rig.Joints[rig.Effectors[effector]];
                matched[joint.Bone] = matched.GetValueOrDefault(joint.Bone) with { Rotation = joint.Rotation };
            }
            var inActorSpace = ActorFullBodyIk.RestTargets(rig, matched);
            foreach (var effector in rotatedPins)
                targets[effector] = targets[effector] with { Rotation = inActorSpace[effector].Rotation };
            if (!ActorFullBodyIk.TrySolve(rig, targets, out solution, out error, out status,
                    BodyIkFollowThreshold, constraintMode: body.ConstraintMode)) return false;
        }
        if (status != BodyIkStatus.Solved) return false;
        foreach (var (bone, channels, previousRotation) in edits)
        {
            if (!channels.Rotation.HasValue || solution.GetValueOrDefault(bone).Rotation is not { } solvedRotation) continue;
            var joint = rig.Joints.First(j => j.Bone == bone);
            if (FkRotationsMatch(solvedRotation, joint.Rotation)) continue;
            // A pin cannot store an FK angle that would only take effect upon releasing its child.
            if (rotatedPins.Any(pin => rig.Joints[rig.Effectors[pin]].Bone == bone)) return false;
            // An entirely cancelled rotation must not replace redo or leave a hidden FK value.
            if (previousRotation is { } start && FkRotationsMatch(start, solvedRotation)) return false;
            // An unpinned joint can help hold a contact while retaining part of the requested rotation.
            status = BodyIkStatus.Partial;
        }
        // Pelvis IK can cancel a requested local translation while all contacts still solve.
        // Reject the entire FK gesture before publishing any of its other channels.
        if (rig.BodyRoot >= 0)
        {
            var root = rig.Joints[rig.BodyRoot];
            if (solution.GetValueOrDefault(root.Bone).Position is { } solvedPosition &&
                Vector3.DistanceSquared(solvedPosition, root.Position) > 1e-12f &&
                edits.Any(edit => edit.Bone == root.Bone && edit.Channels.Position.HasValue)) return false;
        }
        body.Rig = reference;
        body.Targets = targets;
        body.Solution = solution;
        body.FollowError = error;
        body.Status = status;
        if (!sameIkGesture && body.Drag is { } drag && edits.Any(edit => IsInChain(rig, drag.Effector, edit.Bone)))
            body.Drag = null;
        return true;
    }

    internal void ReportViewportIkFrame(ActorBoneId bone, Vector2 mouse, Vector2 viewportOrigin, Vector2 viewportSize,
        Vector4 preview, bool interactive, bool down, bool nativeUsing, bool ownsPointer, bool projectedDrag,
        int dragFrame, Vector3 input, Vector3? attemptedPosition, bool? solveAccepted)
    {
        Vector3? rendered = ReadSelectedActorBoneOverlay(bone, null, out var overlay) && overlay is { } frame
            ? Vector3.Transform(frame.Local.Position ?? Vector3.Zero, frame.ParentToWorld) : null;
        var body = SelectedBoneDraft?.Body;
        Vector3? acceptedTarget = null;
        if (body != null && ActorFullBodyIk.TryEffector(bone, out var effector) &&
            body.Targets.TryGetValue(effector, out var target))
            acceptedTarget = target.Position;
        log.Information("AAA IK view {Bone} frame {DragFrame} mouse {Mouse} viewport {ViewportOrigin}/{ViewportSize} clip {Clip} eligible {Eligible} down {Down} ImGuizmo {Using} owner {Owner} projectedDrag {ProjectedDrag} modelInput {Input} attemptedActor {Attempted} committed {Committed} lastCommittedRequest {Requested} acceptedActor {AcceptedTarget} visibleWorld {Rendered} {Status} {Error}",
            bone.Name, dragFrame, mouse, viewportOrigin, viewportSize, preview, interactive, down, nativeUsing, ownsPointer,
            projectedDrag, input, attemptedPosition, solveAccepted, body?.Drag?.Requested, acceptedTarget, rendered,
            SelectedBodyIkStatus, SelectedBodyIkError);
    }

    internal void ReportBodyIkDrag(ActorBoneId bone)
    {
        if (!ActorFullBodyIk.TryEffector(bone, out var effector) ||
            SelectedActorWorkspaceEntry is not { } actor ||
            SelectedBoneDraft?.Body is not { Drag: { } drag } body ||
            drag.Effector != effector || !body.Targets.TryGetValue(effector, out var accepted)) return;

        var rig = RigWithFkDraft(body.Rig);
        var solved = ActorFullBodyIk.RestTargets(rig, body.Solution)[effector];
        string joints = string.Join(", ", body.Solution.Select(edit => $"{edit.Key.Name}={edit.Value.Rotation}"));
        log.Information("AAA IK slot {Slot}, joint {Joint}, request {Request}, accepted {Accepted}, solved {Solved}, error {Error}, local rotations {Rotations}",
            actor.Binding.ObjectIndex, bone.Name, drag.Requested, accepted.Position, solved.Position, drag.Error, joints);
        if (ReadSelectedBodyRig() is { } renderedRig && Matrix4x4.Invert(renderedRig.ModelToWorld, out var inverse) &&
            TryGetBodyEffectorBone(effector, out var canonical) &&
            ReadSelectedActorBoneOverlay(canonical, null, out var native) && native is { } frame)
        {
            var rendered = Vector3.Transform(frame.Local.Position ?? Vector3.Zero, frame.ParentToWorld * inverse);
            log.Information("AAA IK latest native position {Position}, delta from result {Delta}", rendered,
                Vector3.Distance(solved.Position, rendered));
        }
    }

    private bool EditBodyTargets(BodyEffector[] effectors, bool remove, Vector3? position, bool remember,
        float? kneeBend = null, float? elbowBend = null, bool deferPreview = false, float? followThreshold = null,
        bool temporaryNonLimb = false)
    {
        if (effectors.Length == 0 || SelectedActorWorkspaceEntry is not { } actor) return false;
        var oldDraft = SelectedBoneDraft;
        var previous = CurrentBodyDraft(actor, oldDraft, out _);
        if (previous == null && (remove || oldDraft?.Body != null)) return false;
        if (!remove && position == null && previous != null && effectors.All(effector =>
            previous.Targets.TryGetValue(effector, out var pin) &&
            (kneeBend == null || kneeBend == pin.KneeBendDegrees) && (elbowBend == null || elbowBend == pin.ElbowBendDegrees)))
            return true;
        if (ReadIkReference(previous) is not { } reference) return false;
        var body = previous ?? new BodyIkDraft(reference)
        {
            ConstraintMode = SelectedBodyIkConstraintMode,
        };
        var rig = RigWithFkDraft(reference);
        var targets = new Dictionary<BodyEffector, BodyIkTarget>(body.Targets);
        bool newTemporaryTarget = temporaryNonLimb && position.HasValue && !targets.ContainsKey(effectors[0]);
        bool captureBend = (kneeBend ?? elbowBend) is { } degrees && Math.Abs(degrees) > .001f &&
            targets.GetValueOrDefault(effectors[0]).BendReference == null;
        bool matchVisible = remove || captureBend || effectors.Any(effector => !targets.ContainsKey(effector));
        var frame = previous == null ? null : CurrentPinFrame(body);
        var visible = matchVisible && (body.Solution.Count != 0 || frame?.Corrections.Count > 0)
            ? RigWithFkDraft(reference, includeSolution: true, frame) : rig;
        var matchedFk = new List<(int Joint, ActorBoneAdjustment Value)>();

        if (remove)
        {
            bool changed = false;
            foreach (var effector in effectors) changed |= targets.Remove(effector);
            // The final release has no remaining constraints to pass through TrySolve.
            if (!changed || targets.Count == 0 && !ActorFullBodyIk.IsValidRig(visible)) return false;
            Dictionary<BodyEffector, BodyIkTarget>? visibleTargets = null;
            foreach (var (effector, pin) in body.Targets)
            {
                if (!targets.ContainsKey(effector)) continue;
                var bone = rig.Joints[rig.Effectors[effector]].Bone;
                if (!effectors.Any(released => body.Targets.ContainsKey(released) && IsInChain(rig, released, bone)) ||
                    targets.Keys.Any(other => other != effector && IsInChain(rig, other, bone))) continue;
                // The parent held position while a descendant controlled its orientation.
                // Its orientation pin starts owning the currently visible angle on this frame.
                visibleTargets ??= ActorFullBodyIk.RestTargets(visible, new Dictionary<ActorBoneId, ActorBoneAdjustment>());
                var rotation = visibleTargets[effector].Rotation;
                if (1f - MathF.Abs(Quaternion.Dot(pin.Rotation, rotation)) > 1e-7f)
                    targets[effector] = pin with { Rotation = rotation };
            }
            BodyIkJoint[]? matchedJoints = null;
            for (int i = 0; i < visible.Joints.Length; i++)
            {
                var joint = visible.Joints[i];
                var owned = body.Solution.GetValueOrDefault(joint.Bone)
                    .Overlay(frame?.Corrections.GetValueOrDefault(joint.Bone) ?? default);
                if (!owned.IsEmpty &&
                    effectors.Any(effector => IsInChain(rig, effector, joint.Bone)))
                {
                    // Remaining targets can share this parent. Solve them from the
                    // pose that FK will inherit, including the lowered pelvis.
                    matchedFk.Add((i, new ActorBoneAdjustment(joint.Position, joint.Rotation, joint.Scale).ForChannels(owned)));
                    matchedJoints ??= (BodyIkJoint[])rig.Joints.Clone();
                    matchedJoints[i] = joint;
                }
            }
            if (matchedJoints != null) rig = rig with { Joints = matchedJoints };
        }
        else
        {
            var current = matchVisible ? ActorFullBodyIk.RestTargets(visible, new Dictionary<ActorBoneId, ActorBoneAdjustment>()) : null;
            if (previous == null)
            {
                foreach (var foot in new[] { BodyEffector.LeftFoot, BodyEffector.RightFoot })
                    if (current!.TryGetValue(foot, out var footTarget)) targets[foot] = footTarget;
            }
            foreach (var effector in effectors)
            {
                if (!targets.TryGetValue(effector, out var value) &&
                    (current == null || !current.TryGetValue(effector, out value))) return false;
                if (captureBend)
                {
                    if (ActorFullBodyIk.ReadBendReference(visible, effector) is not { } basis) return false;
                    value = value with { BendReference = basis };
                }
                if (kneeBend is { } kneeDegrees) value = value with { KneeBendDegrees = kneeDegrees };
                if (elbowBend is { } elbowDegrees) value = value with { ElbowBendDegrees = elbowDegrees };
                targets[effector] = value;
            }
        }

        var solution = new Dictionary<ActorBoneId, ActorBoneAdjustment>();
        float dragError = 0, followError = 0;
        var solveStatus = BodyIkStatus.Solved;
        if (position is { } destination)
        {
            var effector = effectors[0];
            // Regrabbing a visible contact can submit its current point with minor rounding.
            // Solving again from the authored base can choose a different bend at that same point.
            if (followThreshold == null && previous != null && previous.Targets.TryGetValue(effector, out var pin) &&
                Vector3.DistanceSquared(pin.Position, destination) <= ActorFullBodyIk.DragTolerance * ActorFullBodyIk.DragTolerance &&
                TryMatchVisiblePins(previous, reference, out solution, out float matchedError, (effector, destination)))
                followError = matchedError;
            else if (!ActorFullBodyIk.TryMoveTarget(rig, targets, effector, targets[effector].Position, destination,
                    out solution, out dragError, out solveStatus, followThreshold ?? BodyIkFollowThreshold, body.ConstraintMode))
            {
                // An unreachable target must not terminate the mouse drag.
                // Keep the last accepted pose for this step, and resume as
                // soon as the held cursor moves back into reachable space.
                if (previous == null || solveStatus is not
                    (BodyIkStatus.TargetLimited or BodyIkStatus.TargetConflict or BodyIkStatus.Partial))
                    return false;
                solution = new Dictionary<ActorBoneId, ActorBoneAdjustment>(previous.Solution);
                dragError = Vector3.Distance(destination, targets[effector].Position);
                solveStatus = BodyIkStatus.TargetLimited;
            }
        }
        else if (targets.Count != 0 &&
            (!ActorFullBodyIk.TrySolve(rig, targets, out solution, out followError, out solveStatus,
                BodyIkFollowThreshold, constraintMode: body.ConstraintMode) ||
             solveStatus != BodyIkStatus.Solved)) return false;
        if (remember) BeginBoneDraftEdit();
        if (!deferPreview) PausePlaybackForPoseEdit();
        var end = rig.Effectors.TryGetValue(effectors[0], out int index) ? rig.Joints[index].Bone : default;
        var draft = GetActorBoneDraft(actor, end);
        body.Rig = reference;
        body.Targets = targets;
        body.Solution = solution;
        if (newTemporaryTarget) body.TemporaryTarget = effectors[0];
        if (body.TemporaryTarget is { } temporary && !targets.ContainsKey(temporary)) body.TemporaryTarget = null;
        if (remove || position.HasValue)
        {
            var authored = new Dictionary<BodyEffector, Vector3>(body.AuthoredPositions);
            foreach (var effector in effectors)
                if (position is { } newPosition && !remove)
                {
                    authored[effector] = newPosition;
                    if (rig.Effectors.TryGetValue(effector, out int targetIndex))
                        draft.AuthoredLimbTargets.Remove(rig.Joints[targetIndex].Bone);
                }
                else authored.Remove(effector);
            body.AuthoredPositions = authored;
        }
        if (position is { } requested) body.Drag = new(effectors[0], requested, dragError, solveStatus);
        else if (body.Drag is { } drag && effectors.Any(effector => SamePinChain(rig, drag.Effector, effector))) body.Drag = null;
        draft.LimbEdit = null;
        body.FollowError = followError;
        body.Status = position.HasValue ? BodyIkStatus.Solved : solveStatus;
        draft.Body = targets.Count == 0 ? null : body;
        actor.PoseConstraintMode = body.ConstraintMode;
        foreach (var (indexInRig, value) in matchedFk)
        {
            var joint = reference.Joints[indexInRig];
            draft.SetValue(joint.Bone, value, body.NativeIdentity, merge: true, new(joint.Position, joint.Rotation, joint.Scale));
        }
        if (!draft.HasContent) boneDrafts.Remove(actor.Id);
        if (!deferPreview) PublishBonePreview();
        return true;
    }

    internal bool AddSelectedBonePoseKeys(KeyframeInterpolationMode interpolation = KeyframeInterpolationMode.Smooth,
        float? directorTime = null) =>
        BakeSelectedBonePose(interpolation, directorTime is { } at ? ActorAnimationTimelineTimeFromDirector(at) : null, continuousRecording: false);

    private bool BakeSelectedBonePose(KeyframeInterpolationMode interpolation, float? actorTime, bool continuousRecording)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || (!IsBoneEditInGPose && !AllowWorldBonePreview)) return false;
        // A muted draft is still editable after unmuting. Only visible sources contribute to this bake.
        var draft = ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Body) ? SelectedBoneDraft : null;
        var manual = draft == null ? new() : CurrentManualEdits(actor.Binding, draft.Values)
            .Where(edit => ActorBoneLanes.For(edit.Key) == ActorBoneLanes.Body)
            .ToDictionary();
        var pose = manual.ToDictionary(edit => edit.Key, edit => edit.Value.Value);
        var bases = manual.ToDictionary(edit => edit.Key, edit => edit.Value.BasePose);
        var body = CurrentBodyDraft(actor, draft, out _);
        if (body == null && draft?.Body != null) return false;
        var solvedBones = new HashSet<ActorBoneId>();
        if (body != null)
        {
            if (ReadIkReference(body) is not { } reference) return false;
            var rig = RigWithFkDraft(reference, includeSolution: true, CurrentPinFrame(body));
            var endpoints = rig.Effectors.Values.ToHashSet();
            for (int i = 0; i < rig.Joints.Length; i++)
            {
                var joint = rig.Joints[i];
                if (joint.SwingLimit <= 0 && !endpoints.Contains(i) && i != rig.BodyRoot) continue;
                var owned = pose.GetValueOrDefault(joint.Bone).Overlay(body.Solution.GetValueOrDefault(joint.Bone));
                var native = reference.Joints[i];
                solvedBones.Add(joint.Bone);
                pose[joint.Bone] = new(owned.Position.HasValue || i == rig.BodyRoot || joint.Position != native.Position
                        ? joint.Position : null,
                    joint.Rotation, owned.Scale.HasValue || joint.Scale != native.Scale ? joint.Scale : null);
                bases[joint.Bone] = new(native.Position, native.Rotation, native.Scale);
            }
        }
        var previews = new List<ActorBonePreview>();
        AppendActorBonePreview(actor, previews, ikInput: true, includeSolution: false);
        var visibleChannels = previews.ToDictionary(edit => edit.Bone);
        ActorBoneId? root = body == null && ReadSelectedBodyRig() is { BodyRoot: >= 0 } liveRig
            ? liveRig.Joints[liveRig.BodyRoot].Bone : null;
        var candidates = ListActorBones().AsEnumerable();
        if (root is { } rootBone) candidates = candidates.Append(rootBone);
        foreach (var bone in candidates.Distinct())
        {
            if (solvedBones.Contains(bone)) continue;
            if (bone != root && !ActorBoneGroups.Includes(ActorBoneGroup.MainJoints, bone, "") &&
                !ActorBoneGroups.Includes(ActorBoneGroup.Fingers, bone, "")) continue;
            var rest = ReadSelectedActorBoneRest(bone);
            if (RetargetNewBoneKeys && rest == null) continue;
            if (!TryReadSelectedActorBone(bone, out var live)) live = default;
            TryReadSelectedActorBoneUnmodified(bone, out var native);
            var value = new ActorBoneAdjustment(bone == root ? live.Position : null, live.Rotation, null);
            var basis = native;
            if (visibleChannels.TryGetValue(bone, out var edit))
            {
                // Keep each authored value paired with the reference used to render that channel.
                // A Rendered channel is absolute, so its new editable offset is relative to this native frame.
                value = value.Overlay(edit.Value);
                var ordinary = edit.Value.Without(edit.RenderedChannels);
                basis = native.Overlay((rest ?? default).Overlay(edit.BasePose ?? default).ForChannels(ordinary));
            }
            else if (pose.TryGetValue(bone, out var manualValue))
            {
                value = value.Overlay(manualValue);
                basis = native.Overlay(bases.GetValueOrDefault(bone));
            }
            if (value.IsEmpty) continue;
            pose[bone] = value;
            bases[bone] = basis;
        }
        return AddActorBoneKeyGroup(pose, interpolation, RetargetNewBoneKeys, actorTime,
            synchronizeTime: !continuousRecording, continuousRecording: continuousRecording, bakedBases: bases, bodyPoseSnapshot: true);
    }
}
