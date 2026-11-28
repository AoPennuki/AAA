#nullable enable
using System;
using System.IO;
using System.Text.Json;
using Dalamud.Plugin.Services;

namespace TimelineRecorder.Game;

internal static class LocalReferenceData
{
    private static string? directory;
    private static IPluginLog? log;

    internal static void Initialize(string configDirectory, IPluginLog pluginLog)
    {
        directory = configDirectory;
        log = pluginLog;
    }

    internal static T? Read<T>(string name) where T : class
    {
        if (directory is null) return null;
        try
        {
            using var stream = File.OpenRead(Path.Combine(directory, name));
            return JsonSerializer.Deserialize<T>(stream);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            log?.Warning("Optional AAA reference {Name} could not be read ({ErrorType})", name, error.GetType().Name);
            return null;
        }
    }
}
