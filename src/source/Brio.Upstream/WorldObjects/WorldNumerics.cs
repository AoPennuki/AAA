using System;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Graphics;
namespace Brio.Core;
public static class WorldNumerics {
    public static bool IsApproximatelySame(this Vector3 me, Vector3 other, float tolerance = 0.000001f)
    {
        return Vector3.Distance(me, other) <= tolerance;
    }

    public static bool IsApproximatelySame(this Quaternion me, Quaternion other, float tolerance = 0.000001f)
    {
        return Quaternion.Dot(me, other) >= 1 - tolerance;
    }

    public static Vector4 ToOpaqueNormalizedColor(this Vector4 color) => new(
        Math.Clamp(color.X, 0f, 1f),
        Math.Clamp(color.Y, 0f, 1f),
        Math.Clamp(color.Z, 0f, 1f),
        1f);

    public static ByteColor ToByteColor(this Vector4 color) => new()
    {
        R = color.X.ToRoundedByteComponent(),
        G = color.Y.ToRoundedByteComponent(),
        B = color.Z.ToRoundedByteComponent(),
        A = byte.MaxValue,
    };

    public static byte ToRoundedByteComponent(this float value)
        => (byte)Math.Clamp((int)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f), 0, 255);


}
