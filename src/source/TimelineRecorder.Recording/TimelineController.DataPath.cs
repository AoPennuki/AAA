using TimelineRecorder.Game;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    public bool TryReadActorDataPath(out ActorDataPath path)
    {
        path=default;return SelectedActorWorkspaceEntry is { } actor&&appearanceDriver?.TryReadBaseDataPath(actor.Binding,out path)==true;
    }
    public bool SetActorDataPath(ushort value)
    {
        if(SelectedActorWorkspaceEntry is not { } actor||appearanceDriver==null||!appearanceDriver.TryRead(actor.Binding,out var current))return false;
        var path=new ActorDataPath(value,0);path=path with {Head=path.GetHead((byte)current.Customize.Tribe)};
        if(!appearanceDriver.TryApplyDataPath(actor.Binding,path))return false;
        CaptureAppearanceForArchive(actor);return true;
    }
}
