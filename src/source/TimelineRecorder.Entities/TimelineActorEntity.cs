using TimelineRecorder.Entities.Capabilities;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Entities;

public sealed class TimelineActorEntity : TimelineEntity
{
	public System.Collections.Generic.HashSet<string> DisabledTracks { get; set; } = new(System.StringComparer.Ordinal);
	public bool Visible { get; set; } = true;
	public bool IndependentOffHand { get; set; }
	public string GroupName { get; set; } = "";
	public bool GroupCollapsed { get; set; }
	public bool GroupVisible { get; set; } = true;
	public ActorBinding Binding { get; set; } = new ActorBinding();

	public ActorTimeline RootTimeline { get; set; } = new ActorTimeline();

	public ActorAnimationTimeline AnimationTimeline { get; set; } = new ActorAnimationTimeline();
	internal long PoseEditRevision { get; set; }
	internal float? BoneKeyPreviewTime { get; set; }
	internal float? RootKeyPreviewTime { get; set; }
	internal BodyIkConstraintMode? PoseConstraintMode { get; set; }
	public bool LoopPlayback { get; set; }
	public float LoopDuration { get; set; }
	public ActorAppearanceArchive? SavedAppearance { get; set; }
	public MirrorRoleAssignment? MirrorAssignment { get; set; }
	internal bool LocalMirrorSelectionOnly { get; set; }
	internal bool UsesLocalPresentation => LocalMirrorSelectionOnly || Binding.LocalEntityGeneration != 0;

	public TimelineActorEntity(string displayName)
		: base(displayName)
	{
		AddCapability(new BindingCapability(this));
		AddCapability(new RootTimelineCapability(this));
		AddCapability(new AnimationTimelineCapability(this));
		AddCapability(new PlaybackCapability(this));
		AddCapability(new ResetCapability(this));
	}
}
