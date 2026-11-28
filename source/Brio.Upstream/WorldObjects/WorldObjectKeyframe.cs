using System.Numerics;
namespace Brio.Services.Timeline;
public struct WorldObjectKeyframe
{
    public Vector3 Position;
    public Quaternion Rotation;

    public Vector3 Scale;
    public Vector4 Color;

    public static WorldObjectKeyframe Lerp(WorldObjectKeyframe a, WorldObjectKeyframe b, float t) => new()
    {
        Position = Vector3.Lerp(a.Position, b.Position, t),
        Rotation = Quaternion.Slerp(a.Rotation, b.Rotation, t),
        Scale = Vector3.Lerp(a.Scale, b.Scale, t),

        Color = Vector4.Lerp(a.Color, b.Color, t)
    };
}

