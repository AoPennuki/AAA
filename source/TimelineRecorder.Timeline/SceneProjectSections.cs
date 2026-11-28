using System;

namespace TimelineRecorder.Timeline;

[Flags]
public enum SceneProjectSections
{
    None = 0,
    Camera = 1 << 0,
    Actors = 1 << 1,
    World = 1 << 2,
    Objects = 1 << 3,
    Effects = 1 << 4,
    Lights = 1 << 5,
    Audio = 1 << 6,
    Director = 1 << 7,
    All = Camera | Actors | World | Objects | Effects | Lights | Audio | Director,
}
