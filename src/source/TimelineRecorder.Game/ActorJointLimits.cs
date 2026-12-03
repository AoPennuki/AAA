using System;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal readonly record struct ActorJointLimit(Vector3 Minimum, Vector3 Maximum)
{
    internal bool IsHinge => Minimum.X == 0 && Maximum.X == 0 && Minimum.Y == 0 && Maximum.Y == 0;

    internal Quaternion Constrain(Quaternion reference, Quaternion rotation)
    {
        var vector = RotationVector(reference, rotation);
        return ApplyBounds(reference, rotation, vector, Minimum, Maximum);
    }

    internal Quaternion ConstrainFromPose(Quaternion reference, Quaternion start, Quaternion rotation)
    {
        var existing = RotationVector(reference, start);
        return ApplyBounds(reference, rotation, RotationVector(reference, rotation),
            Vector3.Min(Minimum, existing), Vector3.Max(Maximum, existing));
    }

    private static Quaternion ApplyBounds(Quaternion reference, Quaternion rotation, Vector3 vector, Vector3 minimum, Vector3 maximum)
    {
        var bounded = Vector3.Clamp(vector, minimum, maximum);
        if (bounded == vector) return rotation;
        float angle = bounded.Length();
        return angle < .00001f ? reference :
            Quaternion.Normalize(reference * Quaternion.CreateFromAxisAngle(bounded / angle, angle));
    }

    internal float HingeDegrees(Quaternion reference, Quaternion rotation) =>
        RotationVector(reference, rotation).Z * (180f / MathF.PI);

    internal float FractionUsed(Quaternion reference, Quaternion rotation)
    {
        var delta = RotationVector(reference, rotation);
        static float Use(float value, float min, float max) => value < 0 ? Math.Abs(value) / Math.Max(-min, .001f) :
            value / Math.Max(max, .001f);
        return Math.Max(Use(delta.X, Minimum.X, Maximum.X),
            Math.Max(Use(delta.Y, Minimum.Y, Maximum.Y), Use(delta.Z, Minimum.Z, Maximum.Z)));
    }

    private static Vector3 RotationVector(Quaternion reference, Quaternion rotation)
    {
        var difference = Quaternion.Normalize(Quaternion.Inverse(reference) * rotation);
        float sign = difference.W < 0 ? -1f : 1f;
        var axis = new Vector3(difference.X, difference.Y, difference.Z) * sign;
        float length = axis.Length();
        return length < .000001f ? Vector3.Zero : axis * (2 * MathF.Atan2(length, Math.Abs(difference.W)) / length);
    }
}

internal static class ActorJointLimits
{
    private static readonly float RelaxedLimit = 140 * (MathF.PI / 180f);
    private static readonly float HighFreedomLimit = 170 * (MathF.PI / 180f);

    internal static ActorJointLimit For(ActorBoneId bone, BodyIkConstraintMode mode = BodyIkConstraintMode.Default)
    {
        var limit = DefaultFor(bone);
        if (mode == BodyIkConstraintMode.Default) return limit;
        if (mode == BodyIkConstraintMode.HighFreedom)
            return new(new(-HighFreedomLimit), new(HighFreedomLimit));

        float minimum = RelaxedLimit;
        var relaxedMinimum = Vector3.Max(limit.Minimum * 1.5f, new Vector3(-minimum));
        var relaxedMaximum = Vector3.Min(limit.Maximum * 1.5f, new Vector3(minimum));
        return new(relaxedMinimum, relaxedMaximum);
    }

    private static ActorJointLimit DefaultFor(ActorBoneId bone)
    {
        string name = bone.Name;
        if (name == "n_root") return Degrees(new(-180, -180, -180), new(180, 180, 180));
        if (name.StartsWith("j_ude_b_", StringComparison.Ordinal)) return Degrees(new(0, 0, -136), new(0, 0, 16));
        if (name.StartsWith("j_asi_c_", StringComparison.Ordinal)) return Degrees(new(0, 0, -13), new(0, 0, 132));
        if (name.StartsWith("j_ude_a_", StringComparison.Ordinal)) return Symmetric(85, 95, 100);
        if (name.StartsWith("j_asi_a_", StringComparison.Ordinal)) return Symmetric(42, 65, 100);
        if (name.StartsWith("j_sako_", StringComparison.Ordinal)) return Symmetric(17, 24, 30);
        if (name.StartsWith("j_sebo_", StringComparison.Ordinal)) return Symmetric(15, 15, 16);
        if (name is "n_hara" or "j_kosi") return Symmetric(15, 15, 15);
        if (name.Contains("kubi", StringComparison.Ordinal) || name is "j_kao") return Symmetric(35, 55, 25);
        if (name.StartsWith("j_asi_d_", StringComparison.Ordinal)) return Degrees(new(-22, -35, -45), new(22, 35, 60));
        if (name.StartsWith("j_te_", StringComparison.Ordinal) || name.StartsWith("j_hand_", StringComparison.Ordinal))
            return Symmetric(40, 38, 75);
        return Symmetric(65, 65, 65);
    }

    private static ActorJointLimit Symmetric(float x, float y, float z)
    {
        var magnitude = new Vector3(x, y, z);
        return Degrees(-magnitude, magnitude);
    }

    private static ActorJointLimit Degrees(Vector3 minimum, Vector3 maximum) =>
        new(minimum * (MathF.PI / 180f), maximum * (MathF.PI / 180f));
}
