using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

// Server preset export for the headless host. It reuses the normal scene project
// snapshot, so world objects, keyframes, environment and director rules stay identical
// to what the full AAA client already saves.
public sealed partial class TimelineController
{
    private static readonly JsonSerializerOptions PresetJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ExportWorldPreset(string path, ushort territory, Vector3 spawn, float rotation,
        string territoryCode = "", string buildStamp = "")
    {
        if (string.IsNullOrWhiteSpace(path))
            return "预设路径为空。";
        try
        {
            var project = BuildSceneProject(captureLiveAppearance: true, includeRoomPlacements: true);
            var preset = new WorldPresetFile
            {
                Name = string.IsNullOrWhiteSpace(project.ProjectName)
                    ? Path.GetFileNameWithoutExtension(path) : project.ProjectName,
                TerritoryType = territory,
                TerritoryCode = territoryCode ?? string.Empty,
                SpawnPosition = spawn,
                SpawnRotation = rotation,
                ShowCycleSeconds = project.Duration > 0 ? project.Duration : 0,
                CreatedUtc = DateTime.UtcNow.ToString("O"),
                BuildStamp = buildStamp ?? string.Empty,
                Project = project,
            };
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, JsonSerializer.Serialize(preset, PresetJson));
            return $"已导出世界预设：{path}（地图 {territory}，物体 {preset.Project.SceneObjects.Count}，演员 {preset.Project.Actors.Count}）";
        }
        catch (Exception error)
        {
            log?.Warning(error, "AAA world preset export failed.");
            return "世界预设导出失败：" + error.Message;
        }
    }
}
