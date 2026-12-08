using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTimelinePanel
{
	private void DrawActorBlendTrack(Vector2 origin, float duration, float pixelsPerSecond)
	{
		DrawTrackBase(origin, trackLayout.Y("blend"), UiText.T("混合动画", "Blend Animation", "ブレンドアニメーション"), pixelsPerSecond, "blend", "actor_blend_main");
		if (VisibleActorEntries.Count > 0)
		{
			var keys = blendKeys.RefreshFiltered(VisibleActorEntries, static a => a.AnimationTimeline.Keyframes, static k => k.Time, static k => k.Blend);
			for (int i = 0; i < keys.Count; i++)
			{
				var row = keys[i]; string token = ActorKeyToken(row.Entry.Id, "anim", row.Key.Id);
				DrawKey("blend_key_" + row.Entry.Id + row.Key.Id, "blend", i, token, origin, trackLayout.Y("blend"), row.Key.Time, false, duration, pixelsPerSecond,
					() => { state.Selection = DirectorSelectionKind.Actor; state.SelectedActorId = row.Entry.Id; controller.SelectActorWorkspaceEntry(row.Entry.Id); controller.SelectActorAnimationKeyframe(row.Index, controller.ActorAnimationState.PreviewOnSelect); },
					hitNeighbors: NeighborTimes(keys, i, static item => item.Time));
			}
		}
		else
		{
			var keys = controller.ActorAnimationTimeline.Keyframes;
			for (int i = 0; i < keys.Count; i++)
			{
				var key = keys[i]; int index = i;
				if (!key.Blend) continue;
				DrawKey("blend_key_" + key.Id, "blend", i, "anim:" + key.Id, origin, trackLayout.Y("blend"), key.Time, false, duration, pixelsPerSecond,
					() => controller.SelectActorAnimationKeyframe(index, controller.ActorAnimationState.PreviewOnSelect),
					hitNeighbors: NeighborTimes(keys, i, static item => item.Time, static item => item.Blend));
			}
		}
	}
	private IEnumerable<string> GetActorBlendRangeTokens(int min, int max)
	{
		if (VisibleActorEntries.Count > 0)
			return blendKeys.RefreshFiltered(VisibleActorEntries, static a => a.AnimationTimeline.Keyframes, static k => k.Time, static k => k.Blend)
				.Skip(min).Take(max - min + 1).Select(r => ActorKeyToken(r.Entry.Id, "anim", r.Key.Id));
		return controller.ActorAnimationTimeline.Keyframes.Where(k => k.Blend).Skip(min).Take(max - min + 1).Select(k => "anim:" + k.Id);
	}
}
