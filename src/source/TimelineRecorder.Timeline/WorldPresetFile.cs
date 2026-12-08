using System.Numerics;

namespace TimelineRecorder.Timeline;

// Headless host world preset: everything a server needs to describe a permanent
// sightseeing room without loading any model or running a game client.
public sealed class WorldPresetFile
{
    public int Version { get; set; } = 1;

    public string Name { get; set; } = string.Empty;

    public ushort TerritoryType { get; set; }

    public string TerritoryCode { get; set; } = string.Empty;

    public Vector3 SpawnPosition { get; set; }

    public float SpawnRotation { get; set; }

    // Loop period of the public show; clients derive progress from the shared clock.
    public float ShowCycleSeconds { get; set; }

    public string CreatedUtc { get; set; } = string.Empty;

    public string BuildStamp { get; set; } = string.Empty;

    // Scene, world objects, actors, timeline keyframes, environment and director rules.
    public SceneProjectFile Project { get; set; } = new();
}
