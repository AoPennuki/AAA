using System.Numerics;

namespace TimelineRecorder.Timeline;

public sealed class ActorGazePose
{
	public float Time { get; set; }
	// Torso=1, Head=2, Eyes=4; live observations include all three.
	public uint Channels { get; set; } = 7;
	// Live UI ownership is separate from the client's current enabled modes.
	public uint ControlledChannels { get; set; }
	internal (ulong Torso, ulong Head, ulong Eyes) RoomObjectTargets { get; set; }

	public bool TorsoEnabled { get; set; }

	public Vector3 TorsoTarget { get; set; }
	public uint? TorsoNativeMode { get; set; }
	public ulong TorsoNativeTargetId { get; set; }
	public bool TorsoFollowCamera { get; set; }

	public bool HeadEnabled { get; set; }

	public Vector3 HeadTarget { get; set; }
	public uint? HeadNativeMode { get; set; }
	public ulong HeadNativeTargetId { get; set; }
	public bool HeadFollowCamera { get; set; }

	public bool EyesEnabled { get; set; }

	public Vector3 EyesTarget { get; set; }
	public uint? EyesNativeMode { get; set; }
	public ulong EyesNativeTargetId { get; set; }
	public bool EyesFollowCamera { get; set; }
}
