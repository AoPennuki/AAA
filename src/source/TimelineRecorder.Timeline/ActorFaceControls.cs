#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Timeline;

public enum ActorFaceControl
{
    JawOpen, LeftLid, RightLid, LeftBrow, RightBrow, LeftMouthCorner, RightMouthCorner,
    MouthWidth, JawSide, UpperLipLift, LowerLipDrop, LipPucker,
    LeftLowerLid, RightLowerLid, LeftInnerBrow, RightInnerBrow, LeftCheek, RightCheek,
    LeftMouthPull, RightMouthPull, LeftUpperLipLift, RightUpperLipLift, LeftLowerLipDrop, RightLowerLipDrop,
    LeftNostril, RightNostril, LeftEyeHorizontal, LeftEyeVertical, RightEyeHorizontal, RightEyeVertical,
    ExpressionSmileLeft, ExpressionSmileRight, ExpressionGrinLeft, ExpressionGrinRight,
    ExpressionFrownLeft, ExpressionFrownRight, ExpressionLipPucker, ExpressionUpperLipOpen,
    ExpressionLowerLipOpen, ExpressionJawOpen, ExpressionCheekRaiseLeft, ExpressionCheekRaiseRight,
    ExpressionBrowUpLeft, ExpressionBrowUpRight, ExpressionBrowFurrowLeft, ExpressionBrowFurrowRight,
    ExpressionBlinkLeft, ExpressionBlinkRight, ExpressionEyeWideLeft, ExpressionEyeWideRight,
    UpperTeeth, LowerTeeth, TongueBase, TongueMiddle, TongueTip, TongueForward, TongueSide,
    LeftUpperLid, RightUpperLid
}

public readonly record struct ActorFaceOverride(
    [property: JsonRequired, JsonConverter(typeof(JsonStringEnumConverter<ActorFaceControl>))] ActorFaceControl Control,
    [property: JsonRequired] float Amount)
{
    public bool IsValid() => Enum.IsDefined(Control) && float.IsFinite(Amount) &&
        Amount >= ActorFaceControls.Minimum(Control) && Amount <= ActorFaceControls.Maximum(Control);
}

internal readonly record struct ActorFaceBinding(ActorFaceControl Control, ActorBoneId Bone, Vector3 Offset, float Pitch)
{
    internal Vector4 Basis => new(Offset, Pitch);
}

internal readonly record struct ActorFaceExpressionBinding(ActorFaceControl Control, ActorBoneId Bone,
    Vector3 Position, Quaternion Rotation, Vector3 Scale);

internal static class ActorFaceControls
{
    private static readonly Lazy<JsonDocument> KtisisExpressionData = new(LoadKtisisExpressions);
    // Calibrated in eye spans so the translation range follows the size of the face.
    // Each rig uses the names it exposes in its face partial.
    private readonly record struct Target(ActorFaceControl Control, string Name, Vector3 Offset, float Pitch = 0);
    private static readonly Target[] Targets =
    [
        new(ActorFaceControl.JawOpen, "j_f_ago", Vector3.Zero, -.25f),
        // Match the stronger Ktisis Expressions response at the same slider value.
        new(ActorFaceControl.JawOpen, "j_f_ulip", new(0, .039f, 0)),
        new(ActorFaceControl.JawOpen, "j_f_dlip", new(0, -.060f, 0)),
        new(ActorFaceControl.JawSide, "j_f_ago", new(0, 0, .075f)),
        new(ActorFaceControl.LeftEyeHorizontal, "j_f_eye_l", Vector3.Zero),
        new(ActorFaceControl.LeftEyeVertical, "j_f_eye_l", Vector3.Zero),
        new(ActorFaceControl.RightEyeHorizontal, "j_f_eye_r", Vector3.Zero),
        new(ActorFaceControl.RightEyeVertical, "j_f_eye_r", Vector3.Zero),
        new(ActorFaceControl.UpperLipLift, "j_f_ulip", new(0, .095f, 0)),
        new(ActorFaceControl.LowerLipDrop, "j_f_dlip", new(0, -.095f, 0)),
        new(ActorFaceControl.LipPucker, "j_f_ulip", new(.128f, 0, 0)),
        new(ActorFaceControl.LipPucker, "j_f_dlip", new(.113f, 0, 0)),
        new(ActorFaceControl.UpperTeeth, "j_f_hagukiup", new(0, .06f, 0)),
        new(ActorFaceControl.LowerTeeth, "j_f_hagukidn", new(0, .07f, 0), -.08f),
        new(ActorFaceControl.TongueBase, "j_f_bero_01", new(0, .08f, 0), .18f),
        new(ActorFaceControl.TongueMiddle, "j_f_bero_02", new(0, .08f, 0), .22f),
        new(ActorFaceControl.TongueTip, "j_f_bero_03", new(0, .08f, 0), .26f),
        new(ActorFaceControl.TongueForward, "j_f_bero_01", new(.06f, 0, 0)),
        new(ActorFaceControl.TongueForward, "j_f_bero_02", new(.09f, 0, 0)),
        new(ActorFaceControl.TongueForward, "j_f_bero_03", new(.12f, 0, 0)),
        new(ActorFaceControl.TongueSide, "j_f_bero_01", new(0, 0, .04f)),
        new(ActorFaceControl.TongueSide, "j_f_bero_02", new(0, 0, .06f)),
        new(ActorFaceControl.TongueSide, "j_f_bero_03", new(0, 0, .08f)),
        .. Side(false),
        .. Side(true),
    ];

    private static IEnumerable<Target> Side(bool right)
    {
        var s = right ? "_r" : "_l";
        float outward = right ? 1 : -1;
        var lid = right ? ActorFaceControl.RightLid : ActorFaceControl.LeftLid;
        var upperLid = right ? ActorFaceControl.RightUpperLid : ActorFaceControl.LeftUpperLid;
        var lowerLid = right ? ActorFaceControl.RightLowerLid : ActorFaceControl.LeftLowerLid;
        var brow = right ? ActorFaceControl.RightBrow : ActorFaceControl.LeftBrow;
        var innerBrow = right ? ActorFaceControl.RightInnerBrow : ActorFaceControl.LeftInnerBrow;
        var corner = right ? ActorFaceControl.RightMouthCorner : ActorFaceControl.LeftMouthCorner;
        var pull = right ? ActorFaceControl.RightMouthPull : ActorFaceControl.LeftMouthPull;
        var upperLip = right ? ActorFaceControl.RightUpperLipLift : ActorFaceControl.LeftUpperLipLift;
        var lowerLip = right ? ActorFaceControl.RightLowerLipDrop : ActorFaceControl.LeftLowerLipDrop;
        var cheek = right ? ActorFaceControl.RightCheek : ActorFaceControl.LeftCheek;
        var nostril = right ? ActorFaceControl.RightNostril : ActorFaceControl.LeftNostril;

        yield return new(ActorFaceControl.JawOpen, "j_f_uslip" + s, new(0, .022f, outward * .024f));
        yield return new(ActorFaceControl.JawOpen, "j_f_dslip" + s, new(0, -.030f, outward * .024f));
        yield return new(ActorFaceControl.JawOpen, "j_f_ulip_01" + s, new(0, .020f, outward * .009f));
        yield return new(ActorFaceControl.JawOpen, "j_f_dlip_01" + s, new(0, -.025f, outward * .009f));

        foreach (string piece in new[] { "01", "02out", "03in" })
        {
            float follow = piece == "01" ? 1 : .64f;
            yield return new(lid, "j_f_mabup_" + piece + s, Vector3.Zero, -.26f * follow);
            yield return new(upperLid, "j_f_mabup_" + piece + s, Vector3.Zero, -.26f * follow);
            yield return new(lid, "j_f_mabdn_" + piece + s, Vector3.Zero, .09f * follow);
            yield return new(lowerLid, "j_f_mabdn_" + piece + s, Vector3.Zero, .11f * follow);
        }

        yield return new(brow, "j_f_mayu" + s, new(0, .085f, 0));
        yield return new(brow, "j_f_mmayu" + s, new(0, .091f, 0));
        yield return new(innerBrow, "j_f_miken_01" + s, new(0, .076f, 0));
        yield return new(innerBrow, "j_f_miken_02" + s, new(0, .064f, 0));
        yield return new(cheek, "j_f_hoho" + s, new(.025f, .09f, 0));
        yield return new(cheek, "j_f_dhoho" + s, new(.012f, .06f, 0));
        yield return new(cheek, "j_f_shoho" + s, new(.010f, .052f, 0));
        yield return new(nostril, "j_f_hana" + s, new(.012f, .016f, outward * .043f));

        foreach (string lip in new[] { "j_f_uslip", "j_f_dslip" })
        {
            yield return new(corner, lip + s, new(0, .111f, outward * .033f));
            yield return new(ActorFaceControl.MouthWidth, lip + s, new(0, 0, outward * .117f));
            yield return new(ActorFaceControl.LipPucker, lip + s, new(.078f, 0, outward * -.066f));
            yield return new(pull, lip + s, new(0, 0, outward * .093f));
        }
        yield return new(pull, "j_f_umlip_01" + s, new(.018f, 0, outward * .068f));
        yield return new(pull, "j_f_dmlip_01" + s, new(.018f, 0, outward * .068f));
        yield return new(corner, "j_f_shoho" + s, new(0, .048f, outward * .018f));
        yield return new(ActorFaceControl.MouthWidth, "j_f_ulip_01" + s, new(0, 0, outward * .048f));
        yield return new(ActorFaceControl.MouthWidth, "j_f_dlip_01" + s, new(0, 0, outward * .048f));
        yield return new(ActorFaceControl.UpperLipLift, "j_f_ulip_01" + s, new(0, .038f, 0));
        yield return new(ActorFaceControl.LowerLipDrop, "j_f_dlip_01" + s, new(0, -.038f, 0));
        yield return new(upperLip, "j_f_ulip_01" + s, new(0, .047f, 0));
        yield return new(upperLip, "j_f_ulip_02" + s, new(0, .028f, 0));
        yield return new(lowerLip, "j_f_dlip_01" + s, new(0, -.047f, 0));
        yield return new(lowerLip, "j_f_dlip_02" + s, new(0, -.028f, 0));
    }

    internal static bool IsEyelid(ActorFaceControl control) =>
        control is ActorFaceControl.LeftLid or ActorFaceControl.RightLid or ActorFaceControl.LeftLowerLid or ActorFaceControl.RightLowerLid or
            ActorFaceControl.LeftUpperLid or ActorFaceControl.RightUpperLid;

    internal static bool IsEyeball(ActorFaceControl control) =>
        control is ActorFaceControl.LeftEyeHorizontal or ActorFaceControl.LeftEyeVertical or
            ActorFaceControl.RightEyeHorizontal or ActorFaceControl.RightEyeVertical;

    internal static bool IsEyeballBone(ActorBoneId bone) =>
        bone.Slot == ActorBoneSlot.Character && bone.Name is "j_f_eye_l" or "j_f_eye_r";

    internal static ActorBoneAdjustment BlendEyeball(ActorBoneAdjustment live,
        ActorBoneAdjustment rest, ActorBoneAdjustment authored)
    {
        if (live.Rotation is not { } liveRotation || rest.Rotation is not { } restRotation ||
            authored.Rotation is not { } authoredRotation) return authored;
        var offset = Quaternion.Normalize(Quaternion.Inverse(restRotation) * authoredRotation);
        return authored with { Rotation = Quaternion.Normalize(liveRotation * offset) };
    }

    internal static bool IsEyelidBone(ActorBoneId bone) =>
        bone.Slot == ActorBoneSlot.Character && EyelidClosureLimit(bone.Name) != 0;

    private static float EyelidClosureLimit(string name)
    {
        float limit = name.StartsWith("j_f_mabup_", StringComparison.Ordinal) || name is "j_f_umab_l" or "j_f_umab_r"
            ? -.26f
            : name.StartsWith("j_f_mabdn_", StringComparison.Ordinal) || name is "j_f_dmab_l" or "j_f_dmab_r"
                ? .20f : 0f;
        return name.Contains("_02out_", StringComparison.Ordinal) || name.Contains("_03in_", StringComparison.Ordinal)
            ? limit * .64f : limit;
    }

    internal static ActorBoneAdjustment BlendEyelid(ActorBoneId bone, ActorBoneAdjustment native,
        ActorBoneAdjustment rest, ActorBoneAdjustment authored)
    {
        if (bone.Slot != ActorBoneSlot.Character) return authored;
        float limit = EyelidClosureLimit(bone.Name);
        if (limit == 0) return authored;

        Vector3? position = authored.Position;
        if (position is { } desired && native.Position is { } livePosition && rest.Position is { } restPosition)
        {
            var delta = desired - restPosition;
            position = delta.LengthSquared() < 1e-12f ? null : livePosition + delta;
        }

        Quaternion? rotation = authored.Rotation;
        if (rotation is { } target && native.Rotation is { } liveRotation && rest.Rotation is { } restRotation)
        {
            var inverseRest = Quaternion.Inverse(restRotation);
            var desiredDelta = Quaternion.Normalize(target * inverseRest);
            float authoredPitch = ZTwist(desiredDelta);
            float nativePitch = ZTwist(Quaternion.Normalize(liveRotation * inverseRest));
            float sign = MathF.Sign(limit);
            float nativeClosure = nativePitch * sign;
            float desiredClosure = authoredPitch * sign;
            float mergedClosure = desiredClosure >= 0
                ? MathF.Max(nativeClosure, desiredClosure)
                : nativeClosure + desiredClosure * (1f - Math.Clamp(nativeClosure / MathF.Abs(limit), 0f, 1f));
            float correction = (mergedClosure - nativeClosure) * sign;
            var authoredSwing = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -authoredPitch) * desiredDelta);
            rotation = MathF.Abs(correction) < 1e-5f && authoredSwing.X * authoredSwing.X + authoredSwing.Y * authoredSwing.Y + authoredSwing.Z * authoredSwing.Z < 1e-10f
                ? null : Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, correction) * authoredSwing * liveRotation);
        }

        return new(position, rotation, authored.Scale);
    }

    private static float ZTwist(Quaternion rotation)
    {
        if (rotation.W < 0) rotation = -rotation;
        return 2 * MathF.Atan2(rotation.Z, rotation.W);
    }

    internal static float Minimum(ActorFaceControl control) => control switch
    {
        ActorFaceControl.JawOpen or ActorFaceControl.LipPucker => 0,
        ActorFaceControl.LeftLid or ActorFaceControl.RightLid => -.35f,
        _ when IsMouthControl(control) => -2.5f,
        _ when IsExpression(control) => 0,
        _ => -1,
    };

    internal static float Maximum(ActorFaceControl control) => control switch
    {
        _ when IsMouthControl(control) => 2.5f,
        _ => 2.5f,
    };

    internal static bool IsExpression(ActorFaceControl control) =>
        control is >= ActorFaceControl.ExpressionSmileLeft and <= ActorFaceControl.ExpressionEyeWideRight;

    internal static bool IsMouthControl(ActorFaceControl control) => control is
        ActorFaceControl.JawOpen or ActorFaceControl.LeftMouthCorner or ActorFaceControl.RightMouthCorner or
        ActorFaceControl.MouthWidth or ActorFaceControl.JawSide or ActorFaceControl.UpperLipLift or
        ActorFaceControl.LowerLipDrop or ActorFaceControl.LipPucker or ActorFaceControl.LeftMouthPull or
        ActorFaceControl.RightMouthPull or ActorFaceControl.LeftUpperLipLift or ActorFaceControl.RightUpperLipLift or
        ActorFaceControl.LeftLowerLipDrop or ActorFaceControl.RightLowerLipDrop;

    private const float EyeballRange = 20 * (MathF.PI / 180f);

    internal static Quaternion ComposeEyeball(Quaternion baseline, float horizontal, float vertical)
    {
        var offset = Quaternion.CreateFromYawPitchRoll(horizontal * EyeballRange, vertical * EyeballRange, 0);
        return Quaternion.Normalize(baseline * offset);
    }

    internal static Vector2 MeasureEyeball(Quaternion rest, Quaternion pose)
    {
        var relative = Quaternion.Normalize(Quaternion.Inverse(rest) * pose);
        var forward = Vector3.Transform(Vector3.UnitZ, relative);
        float horizontal = MathF.Atan2(forward.X, forward.Z);
        float vertical = MathF.Asin(Math.Clamp(-forward.Y, -1f, 1f));
        return new(horizontal / EyeballRange, vertical / EyeballRange);
    }

    internal static ActorFaceBinding[] Bind(IReadOnlyList<ActorBoneId> bones)
    {
        var bindings = bones.Where(static bone => bone.Slot == ActorBoneSlot.Character && bone.Name.StartsWith("j_f_", StringComparison.Ordinal))
            .GroupBy(static bone => bone.Partial)
            .Select(part => BindPartial(part.DistinctBy(static bone => bone.Name).ToDictionary(static bone => bone.Name, StringComparer.Ordinal)))
            .OrderByDescending(static part => part.Select(binding => binding.Bone).Distinct().Count())
            .FirstOrDefault();
        return bindings ?? [];
    }

    private static ActorFaceBinding[] BindPartial(Dictionary<string, ActorBoneId> bones) =>
        Targets.Where(target => bones.ContainsKey(target.Name))
            .Select(target => new ActorFaceBinding(target.Control, bones[target.Name], target.Offset, target.Pitch))
            .ToArray();

    internal static ActorFaceExpressionBinding[] BindExpressions(IReadOnlyList<ActorBoneId> bones,
        int partial, ushort raceSexId, byte faceId)
    {
        string raceId = raceSexId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!KtisisExpressionData.Value.RootElement.TryGetProperty(raceId, out var raceData)) return [];
        var boneMap = bones.Where(bone => bone.Partial == partial && bone.Slot == ActorBoneSlot.Character)
            .DistinctBy(bone => bone.Name).ToDictionary(bone => bone.Name, StringComparer.Ordinal);
        var bindings = new List<ActorFaceExpressionBinding>();
        foreach (var expression in raceData.EnumerateObject())
        {
            if (!TryGetExpressionControl(expression.Name, out var control)) continue;
            JsonElement transforms;
            if (expression.Value.TryGetProperty("Transforms", out var commonTransforms))
                transforms = commonTransforms;
            else if (expression.Value.TryGetProperty("Skeletons", out var skeletons))
            {
                string faceKey = faceId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                transforms = skeletons.TryGetProperty(faceKey, out var faceTransforms)
                    ? faceTransforms : skeletons.EnumerateObject().First().Value;
            }
            else continue;
            foreach (var transform in transforms.EnumerateObject())
            {
                if (!boneMap.TryGetValue(transform.Name, out var bone)) continue;
                var position = ReadVector3(transform.Value.GetProperty("Position"));
                var rotation = ReadQuaternion(transform.Value.GetProperty("Rotation"));
                var scale = ReadVector3(transform.Value.GetProperty("Scale"));
                bindings.Add(new(control, bone, position, rotation, scale));
            }
        }
        return bindings.ToArray();
    }

    private static bool TryGetExpressionControl(string id, out ActorFaceControl control)
    {
        control = id switch
        {
            "BrowUpL" => ActorFaceControl.ExpressionBrowUpLeft,
            "BrowUpR" => ActorFaceControl.ExpressionBrowUpRight,
            "BrowFurrowL" => ActorFaceControl.ExpressionBrowFurrowLeft,
            "BrowFurrowR" => ActorFaceControl.ExpressionBrowFurrowRight,
            "BlinkL" => ActorFaceControl.ExpressionBlinkLeft,
            "BlinkR" => ActorFaceControl.ExpressionBlinkRight,
            "EyeWideL" => ActorFaceControl.ExpressionEyeWideLeft,
            "EyeWideR" => ActorFaceControl.ExpressionEyeWideRight,
            "SmileL" => ActorFaceControl.ExpressionSmileLeft,
            "SmileR" => ActorFaceControl.ExpressionSmileRight,
            "GrinL" => ActorFaceControl.ExpressionGrinLeft,
            "GrinR" => ActorFaceControl.ExpressionGrinRight,
            "FrownL" => ActorFaceControl.ExpressionFrownLeft,
            "FrownR" => ActorFaceControl.ExpressionFrownRight,
            "CheekRaiseL" => ActorFaceControl.ExpressionCheekRaiseLeft,
            "CheekRaiseR" => ActorFaceControl.ExpressionCheekRaiseRight,
            "JawOpen" => ActorFaceControl.ExpressionJawOpen,
            "UpperLipOpen" => ActorFaceControl.ExpressionUpperLipOpen,
            "LowerLipOpen" => ActorFaceControl.ExpressionLowerLipOpen,
            "LipPucker" => ActorFaceControl.ExpressionLipPucker,
            _ => default,
        };
        return IsExpression(control);
    }

    private static JsonDocument LoadKtisisExpressions()
    {
        using var stream = typeof(ActorFaceControls).Assembly
            .GetManifestResourceStream("AAA.KtisisExpressions758.json")
            ?? throw new InvalidOperationException("Ktisis facial expression data is missing.");
        return JsonDocument.Parse(stream);
    }

    private static Vector3 ReadVector3(JsonElement value) =>
        new(value[0].GetSingle(), value[1].GetSingle(), value[2].GetSingle());

    private static Quaternion ReadQuaternion(JsonElement value) =>
        Quaternion.Normalize(new(value[0].GetSingle(), value[1].GetSingle(), value[2].GetSingle(), value[3].GetSingle()));

    internal static Vector4 MeasurePose(ActorBoneAdjustment rest, ActorBoneAdjustment pose, float eyeSpan)
    {
        var position = (pose.Position!.Value - rest.Position!.Value) / eyeSpan;
        var rotation = Quaternion.Normalize(pose.Rotation!.Value * Quaternion.Inverse(rest.Rotation!.Value));
        return new(position, ZTwist(rotation));
    }

    internal static Dictionary<ActorFaceControl, float> MeasureControls(ActorFaceBinding[] bindings,
        Dictionary<ActorBoneId, Vector4> residuals)
    {
        var groups = bindings.Where(binding => !IsEyeball(binding.Control)).GroupBy(binding => binding.Control).ToArray();
        var amounts = groups.ToDictionary(group => group.Key, _ => 0f);
        foreach (var binding in bindings.Where(binding => IsEyeball(binding.Control)))
        {
            var residual = residuals[binding.Bone];
            bool horizontal = binding.Control is ActorFaceControl.LeftEyeHorizontal or ActorFaceControl.RightEyeHorizontal;
            amounts[binding.Control] = Math.Clamp(horizontal ? residual.X : residual.Y, Minimum(binding.Control), Maximum(binding.Control));
        }
        // Fit the controls together so a widened lip corner does not read back
        // as a smile, and cheek motion does not overwrite the same joint.
        for (int iteration = 0; iteration < 16; iteration++)
            foreach (var group in groups)
            {
                float available = 0;
                float weight = 0;
                foreach (var binding in group)
                {
                    available += Vector4.Dot(residuals[binding.Bone], binding.Basis);
                    weight += binding.Basis.LengthSquared();
                }
                if (weight <= 1e-8f) continue;
                float before = amounts[group.Key];
                float after = Math.Clamp(before + available / weight, Minimum(group.Key), Maximum(group.Key));
                amounts[group.Key] = after;
                foreach (var binding in group)
                    residuals[binding.Bone] -= binding.Basis * (after - before);
            }
        return amounts;
    }

    internal static ActorBoneAdjustment Compose(ActorBoneAdjustment baseline, Vector4 amount, float eyeSpan,
        bool position, bool rotation, bool mouth = false)
    {
        var offset = new Vector3(amount.X, amount.Y, amount.Z);
        float maximumOffset = mouth ? .85f : .16f;
        if (offset.LengthSquared() > maximumOffset * maximumOffset)
            offset = Vector3.Normalize(offset) * maximumOffset;
        return new(position ? baseline.Position!.Value + offset * eyeSpan : null,
            rotation ? Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitZ,
                Math.Clamp(amount.W, mouth ? -1.25f : -.34f, mouth ? 1.25f : .34f)) * baseline.Rotation!.Value) : null, null);
    }
}
