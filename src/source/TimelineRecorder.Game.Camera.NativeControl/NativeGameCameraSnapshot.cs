using System.Numerics;

namespace TimelineRecorder.Game.Camera.NativeControl;

public sealed record NativeGameCameraSnapshot(string Name, Vector3 PositionCandidate, Vector3 LookAtCandidate, float DirH, float DirV, float FoV, float Distance, float InterpDistance, float MinDistance, float MaxDistance, bool ShouldResetAngles);
