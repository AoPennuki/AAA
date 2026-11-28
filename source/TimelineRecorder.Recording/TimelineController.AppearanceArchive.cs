using System.Linq;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;
using Brio.Game.Actor.Appearance;

namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    private ActorAppearanceArchive? CaptureAppearanceForArchive(TimelineActorEntity actor)
    {
        // A playing race key is temporary; save the imported/manual base instead.
        if(appearanceDriver?.TryReadBaseAppearance(actor.Binding,out var appearance)==true)
        {
            var saved=ActorAppearanceArchive.FromAppearance(appearance);
            if(appearanceDriver.TryReadBaseShaders(actor.Binding,out var colors))saved.Shaders=colors;
            if(appearanceDriver.TryReadBaseDataPath(actor.Binding,out var path))saved.DataPath=path;
            if(saved.IsValid){actor.SavedAppearance=saved;return saved.Clone();}
        }
        return actor.SavedAppearance?.Clone();
    }
    private bool ApplyArchivedAppearance(TimelineActorEntity actor,ActorAppearanceArchive? saved)
    {
        actor.SavedAppearance=saved?.Clone();
        if(saved==null)return true;
        if(appearanceDriver==null)return false;
        PrepareAppearanceRedraw(actor);
        bool applied=appearanceDriver.TryApply(actor.Binding,saved.ToAppearance(),AppearanceImportOptions.Default);
        if(applied&&saved.Shaders is { } colors)applied=appearanceDriver.TryApplyShaders(actor.Binding,colors);
        if(applied&&saved.DataPath is { } path)applied=appearanceDriver.TryApplyDataPath(actor.Binding,path);
        if(!appearanceDriver.IsRedrawing(actor.Binding))pendingAppearanceRestores.Remove(actor.Id);
        if(applied&&SelectedActorWorkspaceEntry?.Id==actor.Id)ReadActorAppearance();
        return applied;
    }
}
