using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Ui;
internal sealed partial class DirectorTimelinePanel
{
    private readonly DirectorTrackKeys<ActorRaceKeyframe> raceKeys=new();
    private void DrawActorRaceTrack(Vector2 origin,float duration,float pixelsPerSecond)
    {
        float y=trackLayout.Y("race");
        DrawTrackBase(origin,y,UiText.T("种族切换","Race Change"),pixelsPerSecond,"race","actor_race_main");
        var rows=raceKeys.Refresh(VisibleActorEntries,static a=>a.AnimationTimeline.RaceKeyframes,static k=>k.Time);
        for(int i=0;i<rows.Count;i++)
        {
            var row=rows[i];
            DrawKey("race_"+row.Entry.Id+row.Key.Id,"race",i,ActorKeyToken(row.Entry.Id,"race",row.Key.Id),origin,y,row.Key.Time,
                controller.ActorRaceState.SelectedKeyframeId==row.Key.Id,duration,pixelsPerSecond,()=>
                {
                    state.Selection=DirectorSelectionKind.Actor;state.SelectedActorId=row.Entry.Id;
                    controller.SelectActorRaceKeyframe(row.Entry.Id,row.Key.Id);
                });
        }
    }
    private IEnumerable<string> GetActorRaceRangeTokens(int min,int max)=>raceKeys.Refresh(VisibleActorEntries,static a=>a.AnimationTimeline.RaceKeyframes,static k=>k.Time)
        .Skip(min).Take(max-min+1).Select(r=>ActorKeyToken(r.Entry.Id,"race",r.Key.Id));
}
