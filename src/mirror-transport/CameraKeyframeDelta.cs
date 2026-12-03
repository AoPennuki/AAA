using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal static class CameraKeyframeDelta
{
    internal const string Key = "timeline:camera";
    internal const string WriteType = "project_track_patch";

    internal static bool TryCreate(JsonElement before, JsonElement after, out JsonElement patch) =>
        TrackLaneDelta.TryCreate(before, after, camera: true, out patch);

    internal static bool TryApply(JsonElement baseline, JsonElement patch, out JsonElement full) =>
        TrackLaneDelta.TryApply(baseline, patch, camera: true, out full);
}
