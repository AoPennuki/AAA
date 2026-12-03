namespace TimelineRecorder.Timeline;

public sealed class SceneActorSlot
{
	public string[] DisabledTracks { get; set; } = System.Array.Empty<string>();
	public bool Visible { get; set; } = true;
	public bool IndependentOffHand { get; set; }
	public string GroupName { get; set; } = "";
	public bool GroupCollapsed { get; set; }
	public bool GroupVisible { get; set; } = true;
	public int ActorSlot { get; set; }
	public bool LoopPlayback { get; set; }
	public float LoopDuration { get; set; }
	public bool VirtualActor { get; set; }
	[System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
	public MirrorRoleAssignment? MirrorAssignment { get; set; }
	public ActorAppearanceArchive? Appearance { get; set; }

	public string RoleLabel { get; set; } = string.Empty;

	public ActorBinding SavedBindingMetadata { get; set; } = new ActorBinding();
	public string BoneSkeletonIdentity { get; set; } = string.Empty;

	public ActorTimeline RootTimeline { get; set; } = new ActorTimeline();

	public ActorAnimationTimeline AnimationTimeline { get; set; } = new ActorAnimationTimeline();
}
