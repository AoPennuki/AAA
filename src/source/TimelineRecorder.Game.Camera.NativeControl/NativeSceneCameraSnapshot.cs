using System.Numerics;

namespace TimelineRecorder.Game.Camera.NativeControl;

public sealed record NativeSceneCameraSnapshot(string Name, Vector3 Position, Vector3 LookAt, Vector4 Rotation);
