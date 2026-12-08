#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Dalamud.Plugin.Services;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal static class SceneObjectPickerPreferences
{
    private sealed record State
    {
        public SceneObjectKind WorldKind { get; init; } = SceneObjectKind.Furniture;
        public SceneObjectKind WorldModelKind { get; init; } = SceneObjectKind.Model;
        public bool WorldLayout { get; init; }
        public SceneObjectKind VfxKind { get; init; } = SceneObjectKind.StaticVfx;
        public bool AutomaticVfx { get; init; } = true;
        public bool NpcAppearanceForPlayer { get; init; } = true;
        public HashSet<string> Favorites { get; init; } = new(StringComparer.Ordinal);
    }

    private static State current = new();
    private static string? path;
    private static IPluginLog? log;

    internal static void Initialize(string directory, IPluginLog pluginLog)
    {
        path = Path.Combine(directory, "SceneObjectPicker.json");
        log = pluginLog;
        current = new();
        try
        {
            if (File.Exists(path))
                current = JsonSerializer.Deserialize<State>(File.ReadAllText(path)) ?? new();
            if (current.WorldKind == SceneObjectKind.Model && current.WorldModelKind == SceneObjectKind.Furniture)
                current = current with { WorldModelKind = SceneObjectKind.Model, WorldLayout = false };
        }
        catch (Exception error)
        {
            log.Warning(error, "Could not load the AAA scene object picker preferences.");
        }
    }

    internal static SceneObjectKind WorldKind =>
        current.WorldKind is SceneObjectKind.Model or SceneObjectKind.Prop or SceneObjectKind.Furniture
            ? current.WorldKind : SceneObjectKind.Furniture;

    // Anamnesis-style "NPC hack": let a player unit render through the NPC appearance path.
    internal static bool NpcAppearanceForPlayer => current.NpcAppearanceForPlayer;
    internal static void SetNpcAppearanceForPlayer(bool enabled) => Save(current with { NpcAppearanceForPlayer = enabled });

    internal static SceneObjectKind WorldModelKind =>
        current.WorldModelKind == SceneObjectKind.Furniture ? SceneObjectKind.Furniture : SceneObjectKind.Model;

    internal static bool WorldLayout => WorldModelKind == SceneObjectKind.Model && current.WorldLayout;

    internal static (SceneObjectKind Kind, bool Automatic) Vfx =>
        (current.VfxKind == SceneObjectKind.ActorVfx ? SceneObjectKind.ActorVfx : SceneObjectKind.StaticVfx,
            current.AutomaticVfx);

    internal static string FurnitureKey(uint modelKey) =>
        "furniture:" + modelKey.ToString(CultureInfo.InvariantCulture);

    internal static bool IsFavorite(string? key) => key != null && FavoriteSnapshot.Contains(key);
    internal static HashSet<string> FavoriteSnapshot => current.Favorites ?? emptyFavorites;
    private static readonly HashSet<string> emptyFavorites = [];

    internal static void ToggleFavorite(string key)
    {
        var favorites = new HashSet<string>(FavoriteSnapshot, StringComparer.Ordinal);
        if (!favorites.Remove(key)) favorites.Add(key);
        Save(current with { Favorites = favorites });
    }

    internal static void Remember(SceneObjectKind kind, bool confirmedModelChoice = false,
        bool automaticVfx = false, bool worldLayout = false)
    {
        var next = kind is SceneObjectKind.StaticVfx or SceneObjectKind.ActorVfx
            ? current with { VfxKind = kind, AutomaticVfx = automaticVfx }
            : confirmedModelChoice
                ? current with { WorldKind = kind, WorldModelKind = kind, WorldLayout = kind == SceneObjectKind.Model && worldLayout }
                : kind == SceneObjectKind.Model && current.WorldModelKind == SceneObjectKind.Furniture
                    ? current with { WorldKind = kind, WorldModelKind = kind, WorldLayout = false }
                : current with { WorldKind = kind };
        Save(next);
    }

    private static void Save(State next)
    {
        if (next == current) return;
        current = next;
        if (path is not { } destination) return;

        string pending = destination + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(next));
            File.Move(pending, destination, overwrite: true);
        }
        catch (Exception error)
        {
            log?.Warning(error, "Could not save the AAA scene object picker preferences.");
        }
    }
}
