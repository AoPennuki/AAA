using System.Collections.Generic;

namespace TimelineRecorder.Timeline;

public sealed class ActorAnimationTimeline
{
	public int Version { get; set; } = 1;

	public float Duration { get; set; }

	public ActorBinding Binding { get; set; } = new ActorBinding();

	public List<ActorAnimationKeyframe> Keyframes { get; set; } = new List<ActorAnimationKeyframe>();

	public List<ActorLipKeyframe> LipKeyframes { get; set; } = new List<ActorLipKeyframe>();

	public List<ActorGazeKeyframe> GazeKeyframes { get; set; } = new List<ActorGazeKeyframe>();

	public List<NativeEyeKeyframe> NativeEyeKeyframes { get; set; } = new();
	public List<ActorParameterKeyframe> ParameterKeyframes { get; set; } = new();
	public List<ActorRaceKeyframe> RaceKeyframes { get; set; } = new();
	public List<ActorBoneTrack> BoneTracks { get; set; } = new();
	public List<ActorBoneTakeRange> RenderedBoneTakes { get; set; } = new();

	public List<ActorVfxEventKeyframe> VfxEvents { get; set; } = new List<ActorVfxEventKeyframe>();

	// A newly recorded take plays the observed eye target at its recorded time.
	// Existing projects that specify a lead retain their saved value.
	public float EyeLeadSeconds { get; set; }
}
