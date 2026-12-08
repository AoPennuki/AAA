using System.Numerics;
using TimelineRecorder.Mirror.V3;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private static Vector4 RoomActorIdColor(MirrorNativeActorKind kind) => kind switch
    {
        MirrorNativeActorKind.Player => new(.39f, .74f, 1f, 1f),
        MirrorNativeActorKind.Npc => new(.49f, .91f, .52f, 1f),
        _ => new(1f, .39f, .37f, 1f)
    };

}
