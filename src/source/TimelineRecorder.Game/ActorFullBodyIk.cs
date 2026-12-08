#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal readonly record struct BodyEffector(string BoneName)
{
    internal static readonly BodyEffector LeftHand = new("j_te_l");
    internal static readonly BodyEffector RightHand = new("j_te_r");
    internal static readonly BodyEffector LeftFoot = new("j_asi_d_l");
    internal static readonly BodyEffector RightFoot = new("j_asi_d_r");

    internal bool IsArm => this == LeftHand || this == RightHand;
    internal bool IsFoot => this == LeftFoot || this == RightFoot;
    internal bool IsLimb => IsArm || IsFoot;
    internal bool IsPelvis => BoneName is "n_hara" or "j_kosi";
}

internal readonly record struct BodyIkJoint(ActorBoneId Bone, int Parent, Vector3 Position, Quaternion Rotation,
    Vector3 Scale, float SwingLimit, Quaternion? ReferenceRotation = null);
internal readonly record struct BodyIkTarget(Vector3 Position, Quaternion Rotation,
    float KneeBendDegrees = 0, float ElbowBendDegrees = 0, BodyIkBendReference? BendReference = null);
// Neutral limb direction and bend direction in the upper joint's parent space.
internal readonly record struct BodyIkBendReference(Vector3 Axis, Vector3 Pole);
internal readonly record struct BodyIkPose(Vector3 Position, Quaternion Rotation, Vector3 Scale);
internal enum BodyIkStatus { Solved, Partial, TargetLimited, TargetConflict, InvalidInput, NumericalFailure }
internal enum BodyIkConstraintMode { Default, Relaxed, HighFreedom }
internal enum BodyIkFkEditMode { ReleaseAffectedTargets, KeepTargetsConstrained }

internal sealed record BodyIkNativeLayout(nint ActorAddress, nint PoseAddress, uint Territory, bool InGPose,
    nint BonesAddress, nint ParentsAddress, int BoneCount, int[] Indices)
{
    internal ActorBoneRigIdentity Identity { get; init; }
    internal bool SameInstance(BodyIkNativeLayout? other) => other != null && Identity == other.Identity && ActorAddress == other.ActorAddress &&
        PoseAddress == other.PoseAddress && Territory == other.Territory && InGPose == other.InGPose &&
        BonesAddress == other.BonesAddress && ParentsAddress == other.ParentsAddress && BoneCount == other.BoneCount;
}
internal sealed record BodyIkPreview(ActorBinding Actor, BodyIkRig Rig, IReadOnlyDictionary<BodyEffector, BodyIkTarget> Targets,
    BodyIkConstraintMode ConstraintMode, float FollowThreshold);
internal readonly record struct BodyIkRecordSample(float Time, long Revision);
internal sealed record BodyIkFrame(IReadOnlyDictionary<ActorBoneId, ActorBoneAdjustment> Corrections, BodyIkStatus Status, float Error);

internal sealed record BodyIkRig(BodyIkJoint[] joints, IReadOnlyDictionary<BodyEffector, int> effectors,
    int bodyRoot, Matrix4x4 modelToWorld)
{
    public BodyIkJoint[] Joints { get; init; } = joints;
    public IReadOnlyDictionary<BodyEffector, int> Effectors { get; } = effectors;
    public int BodyRoot { get; } = bodyRoot;
    public Matrix4x4 ModelToWorld { get; init; } = modelToWorld;
    public nint NativeSkeleton { get; init; }
    public nint NativeRig { get; init; }
    public BodyIkNativeLayout? NativeLayout { get; init; }
    internal ActorBoneRigIdentity Identity => NativeLayout?.Identity ?? new(NativeSkeleton, NativeRig);
}

internal static class ActorFullBodyIk
{
    private const float AngularEpsilon = .0001f;
    private const int Iterations = 30;
    internal const float DragTolerance = .003f;
    private const int ReachSearchSteps = 8;
    internal const float DefaultFollowThreshold = .60f;

    private readonly record struct AnimatedHinge(Vector3 Axis, float Flexion)
    {
        internal Quaternion Constrain(BodyIkJoint joint, ActorJointLimit limits, Quaternion candidate)
        {
            var delta = Quaternion.Normalize(Quaternion.Inverse(joint.Rotation) * candidate);
            if (delta.W < 0) delta = -delta;
            float turn = 2f * MathF.Atan2(Vector3.Dot(new Vector3(delta.X, delta.Y, delta.Z), Axis), delta.W);
            // Preserve an existing animated pose at the boundary and only allow
            // motion back toward the anatomical envelope if it starts outside it.
            float minimum = Math.Min(0, limits.Minimum.Z - Flexion);
            float maximum = Math.Max(0, limits.Maximum.Z - Flexion);
            return Quaternion.Normalize(joint.Rotation * Quaternion.CreateFromAxisAngle(Axis, Math.Clamp(turn, minimum, maximum)));
        }
    }

    internal static bool TryEffector(ActorBoneId bone, out BodyEffector effector)
    {
        effector = new(bone.Name switch
        {
            "j_hand_l" => BodyEffector.LeftHand.BoneName,
            "j_hand_r" => BodyEffector.RightHand.BoneName,
            _ => bone.Name,
        });
        return bone.Name != "n_root" && bone.Slot == ActorBoneSlot.Character &&
            ActorBoneGroups.Includes(ActorBoneGroup.MainJoints, bone, "");
    }

    internal static BodyIkPose[] Forward(BodyIkRig rig, IReadOnlyList<Vector3> offsets, IReadOnlyList<Quaternion> rotations)
    {
        var model = new BodyIkPose[rig.Joints.Length];
        Evaluate(rig, offsets, rotations, model);
        return model;
    }

    internal static Dictionary<BodyEffector, BodyIkTarget> RestTargets(BodyIkRig rig,
        IReadOnlyDictionary<ActorBoneId, ActorBoneAdjustment> adjustments)
    {
        var pose = Forward(rig,
            rig.Joints.Select(j => adjustments.GetValueOrDefault(j.Bone).Position ?? j.Position).ToArray(),
            rig.Joints.Select(j => adjustments.GetValueOrDefault(j.Bone).Rotation ?? j.Rotation).ToArray());
        var worldRotation = Matrix4x4.Decompose(rig.ModelToWorld, out _, out var rotation, out _)
            ? rotation : Quaternion.Identity;
        return rig.Effectors.ToDictionary(x => x.Key, x => new BodyIkTarget(
            Vector3.Transform(pose[x.Value].Position, rig.ModelToWorld),
            Quaternion.Normalize(worldRotation * pose[x.Value].Rotation)));
    }

    internal static bool TryMoveTarget(BodyIkRig rig, Dictionary<BodyEffector, BodyIkTarget> targets,
        BodyEffector effector, Vector3 from, Vector3 destination,
        out Dictionary<ActorBoneId, ActorBoneAdjustment> pose, out float error,
        float followThreshold = DefaultFollowThreshold) =>
        TryMoveTarget(rig, targets, effector, from, destination, out pose, out error, out _, followThreshold);

    internal static bool TryMoveTarget(BodyIkRig rig, Dictionary<BodyEffector, BodyIkTarget> targets,
        BodyEffector effector, Vector3 from, Vector3 destination,
        out Dictionary<ActorBoneId, ActorBoneAdjustment> pose, out float error, out BodyIkStatus status,
        float followThreshold = DefaultFollowThreshold, BodyIkConstraintMode constraintMode = BodyIkConstraintMode.Default)
    {
        pose = new();
        error = 0;
        status = BodyIkStatus.InvalidInput;
        if (!IsValidRig(rig) || targets.Any(target => !IsValidTarget(target.Value)) ||
            !targets.TryGetValue(effector, out var original) || !rig.Effectors.ContainsKey(effector) ||
            !IsFinite(from) || !IsFinite(destination) ||
            !float.IsFinite(followThreshold) || !Enum.IsDefined(constraintMode) ||
            !Matrix4x4.Invert(rig.ModelToWorld, out var inverse)) return false;

        var workingTargets = new Dictionary<BodyEffector, BodyIkTarget>(targets);
        var start = original with { Position = from };
        var bounded = BoundDragDestination(rig, effector, destination, inverse);
        float startError = Vector3.Distance(from, destination);
        workingTargets[effector] = start with { Position = bounded };
        // Outside the arm's reach, keep a single aim on the shoulder sphere
        // while the cursor sweeps around it. Switching between the weighted
        // body solve and Cartesian backtracking can stall and then jump.
        var armGoal = effector.IsArm ? LimitAtArmReach(rig, effector, destination, inverse) : destination;
        if (armGoal != destination &&
            TryArmWithOtherChainsFixed(armGoal, out var boundaryPose, out var boundaryPoints, out float boundaryError) &&
            boundaryError <= startError + DragTolerance)
        {
            pose = boundaryPose;
            error = boundaryError;
            status = BodyIkStatus.TargetLimited;
            workingTargets[effector] = start with { Position = boundaryPoints[effector].Position };
            CommitTargets();
            return true;
        }
        if (!TrySolve(rig, workingTargets, out pose, out float residual, out status, followThreshold,
                constraintMode: constraintMode)) return false;
        if (residual <= DragTolerance && bounded == destination)
        {
            error = residual;
            status = BodyIkStatus.Solved;
            CommitTargets();
            return true;
        }

        if (workingTargets.Count > 1 && residual > DragTolerance &&
            !TrySolve(rig, workingTargets, out pose, out _, out status, followThreshold, effector, constraintMode)) return false;
        var solved = RestTargets(rig, pose);
        error = Vector3.Distance(solved[effector].Position, destination);
        bool pinsHeld = OtherPinsHeld(solved);
        if (effector.IsArm && workingTargets.Count > 1 && (!pinsHeld || startError - error <= DragTolerance))
        {
            // A shared ancestor can make the weighted solve stall even though
            // the arm itself can still turn toward the cursor.
            if (TryArmWithOtherChainsFixed(LimitAtArmReach(rig, effector, bounded, inverse),
                    out var armPose, out var armPoints, out float armError) &&
                armError < (pinsHeld ? Math.Min(startError, error) : startError))
            {
                pose = armPose;
                solved = armPoints;
                error = armError;
                pinsHeld = true;
            }
        }
        if (pinsHeld && error > startError + DragTolerance)
        {
            // A constrained joint can deflect a full step sideways. Backtrack on the
            // input segment, judging each feasible pose against the original cursor.
            float fraction = 1f;
            for (int i = 0; i < ReachSearchSteps; i++)
            {
                fraction *= .5f;
                workingTargets[effector] = start with { Position = Vector3.Lerp(from, bounded, fraction) };
                if (!TrySolve(rig, workingTargets, out var trial, out _, out _, followThreshold,
                        constraintMode: constraintMode)) continue;

                var points = RestTargets(rig, trial);
                float trialError = Vector3.Distance(points[effector].Position, destination);
                if (trialError >= startError || !OtherPinsHeld(points)) continue;

                pose = trial;
                solved = points;
                error = trialError;
                break;
            }
            if (error > startError + DragTolerance)
            {
                pose = new();
                error = startError;
                status = bounded != destination ? BodyIkStatus.TargetLimited : BodyIkStatus.Partial;
                return false;
            }
        }
        if (pinsHeld)
        {
            // Store the displayed point so a subsequent drag can start on the
            // limb, even when the cursor is still outside its reach.
            workingTargets[effector] = start with { Position = solved[effector].Position };
            status = ClassifyDrag(error);
            CommitTargets();
            return true;
        }

        // Preserve other pins when the requested direction conflicts with them.
        workingTargets[effector] = start;
        if (!TrySolve(rig, workingTargets, out pose, out float initialError, out status, followThreshold,
                constraintMode: constraintMode) || initialError > DragTolerance)
        {
            status = BodyIkStatus.TargetConflict;
            return false;
        }
        float low = 0, high = 1;
        for (int i = 0; i < ReachSearchSteps; i++)
        {
            float fraction = (low + high) * .5f;
            workingTargets[effector] = start with { Position = Vector3.Lerp(from, bounded, fraction) };
            if (TrySolve(rig, workingTargets, out var candidate, out residual, out var candidateStatus, followThreshold,
                    constraintMode: constraintMode) && residual <= DragTolerance)
            {
                pose = candidate;
                low = fraction;
                status = candidateStatus;
            }
            else
                high = fraction;
        }
        // A partial wrist or ankle move can be feasible even when no intermediate
        // target satisfies every residual at once. Try the limb without moving the
        // other pins' ancestors, then check the actual result against every pin.
        if (low == 0f && effector.IsFoot)
        {
            workingTargets[effector] = start with { Position = bounded };
            if (TrySolve(rig, workingTargets, out var trial, out _, out _, followThreshold, effector, constraintMode,
                    preserveOtherChains: true))
            {
                var points = RestTargets(rig, trial);
                float trialError = Vector3.Distance(points[effector].Position, destination);
                if (trialError < startError && OtherPinsHeld(points))
                {
                    pose = trial;
                    error = trialError;
                    workingTargets[effector] = start with { Position = points[effector].Position };
                    status = ClassifyDrag(error);
                    CommitTargets();
                    return true;
                }
            }
        }
        workingTargets[effector] = start with { Position = Vector3.Lerp(from, bounded, low) };
        // The weighted attempt above was discarded. Report the distance from the pose we actually commit.
        error = Vector3.Distance(RestTargets(rig, pose)[effector].Position, destination);
        if (error > startError + DragTolerance)
        {
            pose = new();
            error = startError;
            status = BodyIkStatus.TargetConflict;
            return false;
        }
        status = error <= DragTolerance ? BodyIkStatus.Solved : BodyIkStatus.TargetConflict;
        CommitTargets();
        return true;

        bool TryArmWithOtherChainsFixed(Vector3 goal, out Dictionary<ActorBoneId, ActorBoneAdjustment> trial,
            out Dictionary<BodyEffector, BodyIkTarget> points, out float trialError)
        {
            points = new();
            trialError = float.PositiveInfinity;
            var previousGoal = workingTargets[effector];
            workingTargets[effector] = previousGoal with { Position = goal };
            bool solvedArm = TrySolve(rig, workingTargets, out trial, out _, out _, followThreshold, effector,
                constraintMode, preserveOtherChains: true);
            workingTargets[effector] = previousGoal;
            if (!solvedArm) return false;
            points = RestTargets(rig, trial);
            trialError = Vector3.Distance(points[effector].Position, destination);
            return OtherPinsHeld(points);
        }

        BodyIkStatus ClassifyDrag(float distance)
        {
            if (bounded != destination) return BodyIkStatus.TargetLimited;
            if (distance <= DragTolerance) return BodyIkStatus.Solved;
            if (targets.Count == 1) return BodyIkStatus.Partial;
            var solo = new Dictionary<BodyEffector, BodyIkTarget> { [effector] = start with { Position = bounded } };
            return TrySolve(rig, solo, out _, out float soloError, out _, followThreshold,
                constraintMode: constraintMode) && soloError <= DragTolerance ? BodyIkStatus.TargetConflict : BodyIkStatus.Partial;
        }

        bool OtherPinsHeld(Dictionary<BodyEffector, BodyIkTarget> points) =>
            workingTargets.All(pin => pin.Key == effector ||
                Vector3.Distance(points[pin.Key].Position, pin.Value.Position) <= DragTolerance);

        void CommitTargets()
        {
            targets.Clear();
            foreach (var target in workingTargets) targets.Add(target.Key, target.Value);
        }
    }

    private static Vector3 BoundDragDestination(BodyIkRig rig, BodyEffector effector, Vector3 destination, Matrix4x4 inverse)
    {
        var joints = rig.Joints;
        var model = Forward(rig, joints.Select(joint => joint.Position).ToArray(),
            joints.Select(joint => joint.Rotation).ToArray());
        int end = rig.Effectors[effector];
        int pivot = end;
        float reach = 0, length = 0;
        for (int child = end, parent; (parent = joints[child].Parent) >= 0; child = parent)
        {
            length += Vector3.Distance(model[child].Position, model[parent].Position);
            if (joints[parent].SwingLimit <= 0) continue;
            pivot = parent;
            reach = length;
        }
        // A pelvis handle can translate the skeleton's pose root.
        if (effector.IsPelvis && rig.BodyRoot >= 0) reach = Math.Max(1f, length) * 2f;
        var offset = Vector3.Transform(destination, inverse) - model[pivot].Position;
        double distance = Math.Sqrt((double)offset.X * offset.X + (double)offset.Y * offset.Y + (double)offset.Z * offset.Z);
        return distance > reach && reach > 0
            ? Vector3.Transform(model[pivot].Position + offset * (float)(reach / distance), rig.ModelToWorld)
            : destination;
    }

    private static Vector3 LimitAtArmReach(BodyIkRig rig, BodyEffector effector, Vector3 destination, Matrix4x4 inverse)
    {
        int wrist = rig.Effectors[effector];
        int elbow = FindAncestor(rig, wrist, "j_ude_b_");
        if (elbow < 0) return destination;
        int shoulder = FindAncestor(rig, elbow, "j_ude_a_");
        if (shoulder < 0) return destination;
        var model = Forward(rig, rig.Joints.Select(joint => joint.Position).ToArray(),
            rig.Joints.Select(joint => joint.Rotation).ToArray());
        var pivot = model[shoulder].Position;
        float reach = (Vector3.Distance(pivot, model[elbow].Position) +
            Vector3.Distance(model[elbow].Position, model[wrist].Position)) * .999f;
        var offset = Vector3.Transform(destination, inverse) - pivot;
        float distance = offset.Length();
        return distance > reach && reach > 0
            ? Vector3.Transform(pivot + offset * (reach / distance), rig.ModelToWorld)
            : destination;
    }

    internal static bool TrySolve(BodyIkRig rig, IReadOnlyDictionary<BodyEffector, BodyIkTarget> targets,
        out Dictionary<ActorBoneId, ActorBoneAdjustment> adjustments, out float error,
        float followThreshold = DefaultFollowThreshold, BodyEffector? movingEffector = null) =>
        TrySolve(rig, targets, out adjustments, out error, out _, followThreshold, movingEffector);

    internal static bool TrySolve(BodyIkRig rig, IReadOnlyDictionary<BodyEffector, BodyIkTarget> targets,
        out Dictionary<ActorBoneId, ActorBoneAdjustment> adjustments, out float error, out BodyIkStatus status,
        float followThreshold = DefaultFollowThreshold, BodyEffector? movingEffector = null,
        BodyIkConstraintMode constraintMode = BodyIkConstraintMode.Default) =>
        TrySolve(rig, targets, out adjustments, out error, out status, followThreshold, movingEffector, constraintMode, false);

    internal static bool TrySolvePositions(BodyIkRig rig, IReadOnlyDictionary<BodyEffector, BodyIkTarget> targets,
        BodyIkConstraintMode mode, float followThreshold, out Dictionary<ActorBoneId, ActorBoneAdjustment> adjustments) =>
        TrySolve(rig, targets, out adjustments, out _, out _, followThreshold, null, mode, false, positionsOnly: true);

    private static bool TrySolve(BodyIkRig rig, IReadOnlyDictionary<BodyEffector, BodyIkTarget> targets,
        out Dictionary<ActorBoneId, ActorBoneAdjustment> adjustments, out float error, out BodyIkStatus status,
        float followThreshold, BodyEffector? movingEffector, BodyIkConstraintMode constraintMode, bool preserveOtherChains,
        bool positionsOnly = false)
    {
        adjustments = new();
        error = 0;
        status = BodyIkStatus.InvalidInput;
        if (!IsValidRig(rig) || targets.Count == 0 || targets.Any(target => !IsValidTarget(target.Value)) ||
            !Matrix4x4.Invert(rig.ModelToWorld, out var inverse) ||
            !Matrix4x4.Decompose(rig.ModelToWorld, out _, out var worldRotation, out _) ||
            !ValidRotation(worldRotation) || !float.IsFinite(followThreshold) || !Enum.IsDefined(constraintMode)) return false;
        var inverseRotation = Quaternion.Inverse(worldRotation);
        if (targets.Keys.Any(effector => !rig.Effectors.ContainsKey(effector))) return false;

        var goals = targets.Select(x => (Effector: x.Key, Index: rig.Effectors[x.Key],
            Position: Vector3.Transform(x.Value.Position, inverse),
            Rotation: Quaternion.Normalize(inverseRotation * x.Value.Rotation),
            Weight: (x.Key.IsFoot ? 2f : 1f) * (movingEffector.HasValue && x.Key != movingEffector ? 16f : 1f))).ToArray();
        var joints = rig.Joints;
        var offsets = joints.Select(x => x.Position).ToArray();
        var rotations = joints.Select(x => x.Rotation).ToArray();
        var model = new BodyIkPose[joints.Length];
        var ancestry = new bool[goals.Length, joints.Length];
        for (int i = 0; i < goals.Length; i++)
            for (int p = joints[goals[i].Index].Parent; p >= 0; p = joints[p].Parent)
                ancestry[i, p] = true;

        Evaluate(rig, offsets, rotations, model);
        var movement = new float[joints.Length];
        var angularLimit = new float[joints.Length];
        var tier = new int[joints.Length];
        var limits = joints.Select(joint => ActorJointLimits.For(joint.Bone, constraintMode)).ToArray();
        float limitScale = constraintMode switch
        {
            BodyIkConstraintMode.Relaxed => 1.5f,
            BodyIkConstraintMode.HighFreedom => 2.5f,
            _ => 1f,
        };
        for (int j = 0; j < joints.Length; j++)
        {
            if (joints[j].SwingLimit <= 0) continue;
            if (!Enumerable.Range(0, goals.Length).Any(g => ancestry[g, j])) continue;
            string name = joints[j].Bone.Name;
            tier[j] = j == rig.BodyRoot || name is "n_hara" or "j_kosi" ? 3 :
                name.StartsWith("j_sebo_", StringComparison.Ordinal) ? 2 :
                name.StartsWith("j_sako_", StringComparison.Ordinal) ? 1 : 0;
            // Direct torso and intermediate joint handles use their upstream
            // joints immediately. Hand and foot handles retain limb-first follow.
            movement[j] = tier[j] == 0 ? 1f :
                Enumerable.Range(0, goals.Length).Any(g => ancestry[g, j] && !goals[g].Effector.IsLimb)
                    ? TierMobility(tier[j]) : 0f;
            float tierLimit = constraintMode switch
            {
                BodyIkConstraintMode.Default => tier[j] switch
                {
                    3 => .14f,
                    2 => .22f,
                    _ => joints[j].SwingLimit,
                },
                BodyIkConstraintMode.Relaxed => tier[j] switch
                {
                    3 => .35f,
                    2 => .55f,
                    _ => joints[j].SwingLimit * limitScale,
                },
                _ => joints[j].SwingLimit * limitScale,
            };
            angularLimit[j] = Math.Min(MathF.PI,
                Math.Min(joints[j].SwingLimit * limitScale, tierLimit));
        }

        int root = rig.BodyRoot;
        int pelvisGoal = Array.FindIndex(goals, goal => goal.Effector.IsPelvis);
        bool translatePelvis = root >= 0 && pelvisGoal >= 0;
        if (translatePelvis)
        {
            // Seed the legs from the lowered hips. At full extension the
            // rotational Jacobian cannot shorten a straight leg by itself.
            if (movingEffector is { IsPelvis: true } moving)
                pelvisGoal = Array.FindIndex(goals, goal => goal.Effector == moving);
            var goal = goals[pelvisGoal];
            var shift = goal.Position - model[goal.Index].Position;
            int parent = joints[root].Parent;
            if (parent >= 0)
                shift = Vector3.Transform(shift, Quaternion.Inverse(model[parent].Rotation)) / model[parent].Scale;
            offsets[root] += shift;
            Evaluate(rig, offsets, rotations, model);
        }

        var animatedHinges = new AnimatedHinge?[joints.Length];
        foreach (var goal in goals)
            if (goal.Effector.IsLimb)
                SeedLimb(rig, model, goal.Effector, goal.Index, goal.Position, angularLimit, rotations, animatedHinges,
                    targets[goal.Effector], constraintMode);

        var adjustable = Enumerable.Range(0, joints.Length).Where(j => angularLimit[j] > 0).ToArray();
        // The constrained retry starts from the seeded limbs. Leave joints that can
        // displace another target at that seed while optimizing the moving limb.
        var active = preserveOtherChains
            ? adjustable.Where(j => !Enumerable.Range(0, goals.Length).Any(g =>
                goals[g].Effector != movingEffector && ancestry[g, j])).ToArray()
            : adjustable;
        bool moveRoot = translatePelvis && !preserveOtherChains;
        var limbUsage = new float[goals.Length];
        int translationColumn = active.Length * 3;
        int columns = translationColumn + (moveRoot ? 3 : 0);
        int rows = goals.Length * 3;
        var jacobian = new float[rows, columns];
        var normal = new float[rows, rows];
        var rhs = new float[rows];
        var step = new float[columns];
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            Evaluate(rig, offsets, rotations, model);
            UpdateFollowWeights();
            var rootParent = translatePelvis && joints[root].Parent >= 0
                ? model[joints[root].Parent] : new BodyIkPose(Vector3.Zero, Quaternion.Identity, Vector3.One);
            Array.Clear(jacobian);
            error = 0;
            for (int g = 0; g < goals.Length; g++)
            {
                var goal = goals[g];
                var delta = goal.Position - model[goal.Index].Position;
                error = Math.Max(error, delta.Length());
                int row = g * 3;
                rhs[row] = delta.X * goal.Weight;
                rhs[row + 1] = delta.Y * goal.Weight;
                rhs[row + 2] = delta.Z * goal.Weight;
                if (moveRoot && (goal.Index == root || ancestry[g, root]))
                {
                    WriteColumn(jacobian, row, translationColumn,
                        Vector3.Transform(Vector3.UnitX * rootParent.Scale.X, rootParent.Rotation) * goal.Weight);
                    WriteColumn(jacobian, row, translationColumn + 1,
                        Vector3.Transform(Vector3.UnitY * rootParent.Scale.Y, rootParent.Rotation) * goal.Weight);
                    WriteColumn(jacobian, row, translationColumn + 2,
                        Vector3.Transform(Vector3.UnitZ * rootParent.Scale.Z, rootParent.Rotation) * goal.Weight);
                }
                for (int col = 0; col < active.Length; col++)
                {
                    int joint = active[col];
                    if (!ancestry[g, joint]) continue;
                    var arm = model[goal.Index].Position - model[joint].Position;
                    float mobility = movement[joint];
                    if (mobility <= 0) continue;
                    if (joints[joint].ReferenceRotation.HasValue && limits[joint].IsHinge)
                    {
                        var axis = Vector3.Transform(animatedHinges[joint]?.Axis ?? Vector3.UnitZ, model[joint].Rotation);
                        WriteColumn(jacobian, row, col * 3 + 2, Vector3.Cross(axis, arm) * goal.Weight * mobility);
                        continue;
                    }
                    WriteColumn(jacobian, row, col * 3, Vector3.Cross(Vector3.UnitX, arm) * goal.Weight * mobility);
                    WriteColumn(jacobian, row, col * 3 + 1, Vector3.Cross(Vector3.UnitY, arm) * goal.Weight * mobility);
                    WriteColumn(jacobian, row, col * 3 + 2, Vector3.Cross(Vector3.UnitZ, arm) * goal.Weight * mobility);
                }
            }
            if (!float.IsFinite(error)) { status = BodyIkStatus.NumericalFailure; return false; }
            if (error < .0015f || columns == 0) break;
            for (int r = 0; r < rows; r++)
            for (int c = 0; c < rows; c++)
            {
                float sum = r == c ? .012f : 0f;
                for (int col = 0; col < columns; col++) sum += jacobian[r, col] * jacobian[c, col];
                normal[r, c] = sum;
            }
            if (!SolveNormal(normal, rhs)) { status = BodyIkStatus.NumericalFailure; return false; }
            for (int col = 0; col < columns; col++)
            {
                float sum = 0;
                for (int row = 0; row < rows; row++) sum += jacobian[row, col] * rhs[row];
                step[col] = sum;
            }
            if (moveRoot)
            {
                var translation = new Vector3(step[translationColumn], step[translationColumn + 1], step[translationColumn + 2]);
                float length = translation.Length();
                if (length > .1f) translation *= .1f / length;
                offsets[root] += translation;
            }
            for (int i = 0; i < active.Length; i++)
            {
                int j = active[i], p = joints[j].Parent;
                var axis = joints[j].ReferenceRotation.HasValue && limits[j].IsHinge
                    ? Vector3.Transform(animatedHinges[j]?.Axis ?? Vector3.UnitZ, model[j].Rotation) * step[i * 3 + 2]
                    : new Vector3(step[i * 3], step[i * 3 + 1], step[i * 3 + 2]);
                axis *= movement[j];
                float angle = axis.Length();
                if (angle < AngularEpsilon) continue;
                var delta = Quaternion.CreateFromAxisAngle(axis / angle, Math.Min(.2f, angle));
                var parentRotation = p < 0 ? Quaternion.Identity : model[p].Rotation;
                var updated = Quaternion.Normalize(Quaternion.Inverse(parentRotation) * delta * parentRotation * rotations[j]);
                float limit = tier[j] == 0 ? angularLimit[j] : angularLimit[j] * movement[j] / TierMobility(tier[j]);
                rotations[j] = ConstrainJoint(joints[j], updated, limit, animatedHinges[j], constraintMode);
            }
        }

        Evaluate(rig, offsets, rotations, model);
        error = 0;
        foreach (var goal in goals)
        {
            error = Math.Max(error, Vector3.Distance(model[goal.Index].Position, goal.Position));
            if (positionsOnly) continue;
            // An end rotation cannot be reapplied independently when it
            // also drives the position of another handle.
            if (Enumerable.Range(0, goals.Length).Any(g => ancestry[g, goal.Index])) continue;
            int parent = joints[goal.Index].Parent;
            var rotation = Quaternion.Normalize(parent < 0 ? goal.Rotation : Quaternion.Inverse(model[parent].Rotation) * goal.Rotation);
            rotations[goal.Index] = joints[goal.Index].ReferenceRotation is { } reference
                ? limits[goal.Index].ConstrainFromPose(reference, joints[goal.Index].Rotation, rotation) : rotation;
        }
        if (!float.IsFinite(error)) { status = BodyIkStatus.NumericalFailure; return false; }
        foreach (int i in adjustable.Concat(goals.Select(goal => goal.Index)).Distinct())
        {
            if (!ValidRotation(rotations[i])) { status = BodyIkStatus.NumericalFailure; return false; }
            if (1 - MathF.Abs(Quaternion.Dot(rotations[i], joints[i].Rotation)) > 1e-7f)
                adjustments.Add(joints[i].Bone, new(null, rotations[i], null));
        }
        if (translatePelvis && offsets[root] != joints[root].Position)
        {
            var bone = joints[root].Bone;
            adjustments[bone] = new(offsets[root], adjustments.GetValueOrDefault(bone).Rotation, null);
        }
        status = error <= DragTolerance ? BodyIkStatus.Solved : BodyIkStatus.Partial;
        return true;

        void UpdateFollowWeights()
        {
            // Open neighbouring joints only after the limb has used the
            // configured fraction of its angular range in this solve.
            Array.Clear(limbUsage);
            foreach (int j in active)
            {
                if (tier[j] != 0) continue;
                float delta = 2 * MathF.Acos(Math.Clamp(Math.Abs(Quaternion.Dot(joints[j].Rotation, rotations[j])), 0f, 1f));
                float usage = delta / angularLimit[j];
                if (!animatedHinges[j].HasValue && joints[j].ReferenceRotation is { } reference && delta > .001f)
                    usage = Math.Max(usage, limits[j].FractionUsed(reference, rotations[j]) - limits[j].FractionUsed(reference, joints[j].Rotation));
                for (int g = 0; g < goals.Length; g++)
                    if (ancestry[g, j]) limbUsage[g] = Math.Max(limbUsage[g], usage);
            }
            foreach (int j in active)
            {
                if (tier[j] == 0) continue;
                float usage = 0;
                for (int g = 0; g < goals.Length; g++)
                    if (ancestry[g, j]) usage = Math.Max(usage, limbUsage[g]);
                float threshold = followThreshold + (tier[j] - 1) * .10f;
                float mobility = TierMobility(tier[j]) * FollowWeight(usage, threshold, .20f);
                movement[j] = Math.Max(movement[j], mobility);
            }
        }
    }

    private static float TierMobility(int tier) => tier switch { 1 => .85f, 2 => .6f, _ => .35f };

    internal static BodyIkBendReference? ReadBendReference(BodyIkRig rig, BodyEffector effector)
    {
        if (!effector.IsLimb || !IsValidRig(rig) || !rig.Effectors.TryGetValue(effector, out int end)) return null;
        int middle = FindAncestor(rig, end, effector.IsArm ? "j_ude_b_" : "j_asi_c_");
        int upper = FindAncestor(rig, middle, effector.IsArm ? "j_ude_a_" : "j_asi_a_");
        if (upper < 0 || middle < 0) return null;
        var model = Forward(rig, rig.Joints.Select(j => j.Position).ToArray(), rig.Joints.Select(j => j.Rotation).ToArray());
        return GetBendReference(rig, model, upper, middle, end, effector.IsArm);
    }

    private static BodyIkBendReference? GetBendReference(BodyIkRig rig, BodyIkPose[] model,
        int upper, int middle, int end, bool arm)
    {
        var limb = model[end].Position - model[upper].Position;
        var first = model[middle].Position - model[upper].Position;
        if (limb.LengthSquared() < 1e-10f || first.LengthSquared() < 1e-10f) return null;
        var axis = Vector3.Normalize(limb);
        // Project the current elbow/knee onto the plane normal to the limb.
        var pole = first - Vector3.Dot(first, axis) * axis;
        if (pole.LengthSquared() < first.LengthSquared() * 1e-8f)
        {
            var fallback = arm ? Vector3.Transform(Vector3.UnitY, model[upper].Rotation) :
                Vector3.Cross(axis, Vector3.Transform(Vector3.UnitZ, model[middle].Rotation));
            pole = fallback - Vector3.Dot(fallback, axis) * axis;
            if (pole.LengthSquared() < 1e-8f)
                pole = Vector3.Cross(axis, Math.Abs(axis.Y) < .9f ? Vector3.UnitY : Vector3.UnitX);
        }
        int parent = rig.Joints[upper].Parent;
        var inverse = parent < 0 ? Quaternion.Identity : Quaternion.Inverse(model[parent].Rotation);
        return new(Vector3.Transform(axis, inverse), Vector3.Transform(Vector3.Normalize(pole), inverse));
    }

    private static void SeedLimb(BodyIkRig rig, BodyIkPose[] model, BodyEffector effector, int end,
        Vector3 target, float[] angularLimit, Quaternion[] rotations, AnimatedHinge?[] animatedHinges,
        BodyIkTarget control, BodyIkConstraintMode constraintMode)
    {
        bool arm = effector.IsArm;
        int middle = FindAncestor(rig, end, arm ? "j_ude_b_" : "j_asi_c_");
        int upper = FindAncestor(rig, middle, arm ? "j_ude_a_" : "j_asi_a_");
        if (upper < 0 || middle < 0 || angularLimit[upper] <= 0 || angularLimit[middle] <= 0) return;

        var first = model[middle].Position - model[upper].Position;
        var second = model[end].Position - model[middle].Position;
        float lengthProduct = first.Length() * second.Length();
        if (lengthProduct < .000001f) return;
        float cosine = Math.Clamp(Vector3.Dot(first, second) / lengthProduct, -1f, 1f);
        bool straight = cosine > .9995f;
        bool nativeHinge = rig.Joints[middle].ReferenceRotation.HasValue;
        float hingeSign = arm ? -1f : 1f;
        Vector3? hingeAxis = nativeHinge ? Vector3.UnitZ : null;

        // Imported and native poses can already bend outside the bind-pose
        // plane. Match their current plane before adding any flexion.
        var plane = Vector3.Cross(first, second);
        if (nativeHinge && !straight && plane.LengthSquared() > 1e-12f)
        {
            var axis = Vector3.Transform(Vector3.Normalize(plane) * hingeSign, Quaternion.Inverse(model[middle].Rotation));
            if (Vector3.Dot(axis, Vector3.UnitZ) < .995f)
            {
                hingeAxis = axis;
                animatedHinges[middle] = new(axis, MathF.Acos(cosine) * hingeSign);
            }
        }

        float degrees = arm ? control.ElbowBendDegrees : -control.KneeBendDegrees;
        bool steered = control.BendReference.HasValue || Math.Abs(degrees) > .001f;
        if (!steered && (Vector3.DistanceSquared(target, model[end].Position) < 1e-8f ||
            arm && !nativeHinge && (!straight ||
                Vector3.Distance(target, model[upper].Position) >= (first + second).Length() - .0001f))) return;

        Vector3? bend = null;
        if ((steered || straight) &&
            (control.BendReference ?? GetBendReference(rig, model, upper, middle, end, arm)) is { } basis)
        {
            int parent = rig.Joints[upper].Parent;
            var frame = parent < 0 ? Quaternion.Identity : model[parent].Rotation;
            var aim = target - model[upper].Position;
            if (aim.LengthSquared() > 1e-10f)
            {
                var direction = Vector3.Normalize(aim);
                var axis = Vector3.Transform(basis.Axis, frame);
                var pole = Vector3.Transform(basis.Pole, frame);
                // Preserve bend-plane continuity across the nearly opposite
                // threshold; do not suddenly skip rotation on one side.
                pole = Vector3.Transform(pole, ActorBoneIk.Swing(axis, direction));
                var turn = Quaternion.CreateFromAxisAngle(direction, degrees * MathF.PI / 180f);
                bend = Vector3.Transform(pole, turn);
            }
        }
        var chain = new ActorBoneIkChain(Joint(upper), Joint(middle), Joint(end), Matrix4x4.Identity);
        if (!ActorBoneIk.TrySolve(chain, target, out var seed, bend, hingeAxis, hingeSign)) return;
        rotations[upper] = ConstrainJoint(rig.Joints[upper], seed[chain.Upper.Bone].Rotation!.Value,
            angularLimit[upper], constraintMode: constraintMode);
        rotations[middle] = ConstrainJoint(rig.Joints[middle], seed[chain.Middle.Bone].Rotation!.Value,
            angularLimit[middle], animatedHinges[middle], constraintMode);

        ActorBoneIkJoint Joint(int index)
        {
            int parent = rig.Joints[index].Parent;
            return new(rig.Joints[index].Bone, model[index].Position, model[index].Rotation,
                parent < 0 ? Quaternion.Identity : model[parent].Rotation);
        }
    }

    private static Quaternion ConstrainJoint(BodyIkJoint joint, Quaternion rotation, float limit,
        AnimatedHinge? animatedHinge = null, BodyIkConstraintMode constraintMode = BodyIkConstraintMode.Default)
    {
        var rest = Quaternion.Normalize(joint.Rotation);
        float swing = 2f * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(rest, rotation)), 0, 1));
        if (swing > limit) rotation = Quaternion.Slerp(rest, rotation, limit / swing);
        var limits = ActorJointLimits.For(joint.Bone, constraintMode);
        if (animatedHinge is { } hinge) return hinge.Constrain(joint, limits, rotation);
        if (joint.ReferenceRotation is not { } reference) return rotation;
        return limits.IsHinge ? limits.Constrain(reference, rotation) : limits.ConstrainFromPose(reference, rest, rotation);
    }

    private static int FindAncestor(BodyIkRig rig, int index, string prefix)
    {
        for (int child = index; child >= 0;)
        {
            int parent = rig.Joints[child].Parent;
            if (parent >= 0 && rig.Joints[parent].Bone.Name.StartsWith(prefix, StringComparison.Ordinal)) return parent;
            child = parent;
        }
        return -1;
    }

    private static float FollowWeight(float reach, float threshold, float ramp)
    {
        float amount = Math.Clamp((reach - threshold) / ramp, 0f, 1f);
        return amount * amount * (3f - 2f * amount);
    }

    private static void Evaluate(BodyIkRig rig, IReadOnlyList<Vector3> offsets, IReadOnlyList<Quaternion> rotations, BodyIkPose[] model)
    {
        for (int i = 0; i < rig.Joints.Length; i++)
        {
            var joint = rig.Joints[i];
            if (joint.Parent < 0)
            {
                model[i] = new(offsets[i], rotations[i], joint.Scale);
                continue;
            }
            var parent = model[joint.Parent];
            model[i] = new(parent.Position + Vector3.Transform(offsets[i] * parent.Scale, parent.Rotation),
                Quaternion.Normalize(parent.Rotation * rotations[i]), parent.Scale * joint.Scale);
        }
    }

    private static bool SolveNormal(float[,] a, float[] b)
    {
        for (int p = 0; p < b.Length; p++)
        {
            float pivot = a[p, p];
            if (!float.IsFinite(pivot) || pivot < 1e-8f) return false;
            for (int r = p + 1; r < b.Length; r++)
            {
                float ratio = a[r, p] / pivot;
                for (int c = p + 1; c < b.Length; c++) a[r, c] -= ratio * a[p, c];
                b[r] -= ratio * b[p];
            }
        }
        for (int i = b.Length - 1; i >= 0; i--)
        {
            for (int j = i + 1; j < b.Length; j++) b[i] -= a[i, j] * b[j];
            b[i] /= a[i, i];
        }
        return true;
    }

    private static void WriteColumn(float[,] matrix, int row, int column, Vector3 v)
    {
        matrix[row, column] = v.X;
        matrix[row + 1, column] = v.Y;
        matrix[row + 2, column] = v.Z;
    }

    internal static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    private static bool ValidRotation(Quaternion q) => float.IsFinite(q.LengthSquared()) && q.LengthSquared() > 1e-8f;

    private static bool IsValidTarget(BodyIkTarget target) =>
        IsFinite(target.Position) && ValidRotation(target.Rotation) &&
        float.IsFinite(target.KneeBendDegrees) && Math.Abs(target.KneeBendDegrees) <= 60f &&
        float.IsFinite(target.ElbowBendDegrees) && Math.Abs(target.ElbowBendDegrees) <= 180f &&
        (target.BendReference is not { } basis || Math.Abs(basis.Axis.LengthSquared() - 1f) < .001f &&
            Math.Abs(basis.Pole.LengthSquared() - 1f) < .001f && Math.Abs(Vector3.Dot(basis.Axis, basis.Pole)) < .001f);

    internal static bool IsValidRig(BodyIkRig rig)
    {
        if (rig.Joints is not { Length: > 0 } joints || rig.Effectors == null ||
            rig.BodyRoot < -1 || rig.BodyRoot >= joints.Length || !IsFinite(rig.ModelToWorld) ||
            !Matrix4x4.Invert(rig.ModelToWorld, out _) ||
            !Matrix4x4.Decompose(rig.ModelToWorld, out _, out var worldRotation, out _) || !ValidRotation(worldRotation))
            return false;

        for (int i = 0; i < joints.Length; i++)
        {
            var joint = joints[i];
            if (string.IsNullOrWhiteSpace(joint.Bone.Name) || joint.Bone.Partial != 0 ||
                joint.Bone.Slot != ActorBoneSlot.Character ||
                (i == 0 ? joint.Parent != -1 : joint.Parent < 0 || joint.Parent >= i) ||
                !IsFinite(joint.Position) || !IsFinite(joint.Scale) ||
                Math.Abs(joint.Scale.X) < .0001f || Math.Abs(joint.Scale.Y) < .0001f || Math.Abs(joint.Scale.Z) < .0001f ||
                !ValidRotation(joint.Rotation) || Math.Abs(joint.Rotation.LengthSquared() - 1f) > .01f ||
                !float.IsFinite(joint.SwingLimit) || joint.SwingLimit < 0)
                return false;
        }

        return rig.Effectors.Values.All(index => (uint)index < (uint)joints.Length);
    }

    private static bool IsFinite(Matrix4x4 value) =>
        float.IsFinite(value.M11) && float.IsFinite(value.M12) && float.IsFinite(value.M13) && float.IsFinite(value.M14) &&
        float.IsFinite(value.M21) && float.IsFinite(value.M22) && float.IsFinite(value.M23) && float.IsFinite(value.M24) &&
        float.IsFinite(value.M31) && float.IsFinite(value.M32) && float.IsFinite(value.M33) && float.IsFinite(value.M34) &&
        float.IsFinite(value.M41) && float.IsFinite(value.M42) && float.IsFinite(value.M43) && float.IsFinite(value.M44);
}
