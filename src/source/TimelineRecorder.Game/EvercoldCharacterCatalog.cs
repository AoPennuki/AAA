#nullable enable
using System.Collections.Generic;
using System.Linq;
using Brio.Game.Actor.Appearance;
using Brio.Resources;
using Brio.Resources.Extra;
using Lumina.Excel.Sheets;

namespace TimelineRecorder.Game;

internal static class EvercoldCharacterCatalog
{
    private sealed record HairEntry(byte FeatureId, uint CustomizeRowId, ushort DataPath, string Model, string[] Icons);
    private sealed record ModelEntry(ushort DataPath, string Model, string[] Materials);
    private sealed record EquipmentEntry(string Code, ushort SetId, string Slot, byte Variant, string Imc,
        ModelEntry[] Models, uint LocalItemId, string LocalItemName);
    private sealed record VfxEntry(string Path, string[] MissingDependencies);
    private sealed record SkillEntry(uint ActionId, string Group, string Name, uint CastTimelineId,
        uint ReleaseTimelineId, uint HitTimelineId);
    private sealed record MonsterEntry(int Model, uint Row, uint NameId, string Group, string Name, string ModelPath);
    private sealed record Catalog(HairEntry[] Hair, EquipmentEntry[] Equipment, VfxEntry[] Vfx,
        SkillEntry[] Skills, MonsterEntry[] Monsters);

    private static readonly System.Lazy<Catalog> Entries = new(() =>
        new ResourceProvider().GetResourceDocument<Catalog>("Data.EvercoldCharacterAssets.cn758.json"));

    internal static IEnumerable<(int Id, uint Icon)> HairFor(GameDataProvider game, ushort dataPath)
    {
        foreach (var entry in Entries.Value.Hair)
        {
            // A zero data path means the live actor could not be read; fall back to every
            // registered body variant instead of hiding the whole Evercold hair set.
            if ((dataPath != 0 && entry.DataPath != dataPath) || !game.FileExists(entry.Model))
                continue;

            if (!game.GetExcelSheet<CharaMakeCustomize>().TryGetRow(entry.CustomizeRowId, out var row)
                || row.FeatureID != entry.FeatureId)
                continue;

            uint icon = entry.Icons.Any(game.FileExists) ? row.Icon : 0;
            yield return (entry.FeatureId, icon);
        }
    }

    internal static IEnumerable<string> VfxPaths() => Entries.Value.Vfx
        .Where(entry => entry.MissingDependencies.Length == 0)
        .Select(entry => entry.Path);

    // The registry can be present while the client still misses the Evercold resource pack.
    internal static bool HairRegistered => Entries.Value.Hair.Length != 0;
    internal static bool HairResourcesAvailable(GameDataProvider game) =>
        Entries.Value.Hair.Any(entry => game.FileExists(entry.Model));

    internal static IEnumerable<(ModelDatabase.ModelInfo Model, uint LocalItemId, string LocalItemName)> Gear(
        GameDataProvider game)
    {
        foreach (var entry in Entries.Value.Equipment)
        {
            if (!System.Enum.TryParse<ActorEquipSlot>(entry.Slot, out var slot) || !game.FileExists(entry.Imc))
                continue;

            var paths = entry.Models.Where(model => game.FileExists(model.Model) && model.Materials.All(game.FileExists))
                .Select(model => model.DataPath).ToHashSet();
            if (paths.Count == 0)
                continue;

            var modelId = new FFXIVClientStructs.FFXIV.Client.Game.Character.EquipmentModelId
            {
                Id = entry.SetId,
                Variant = entry.Variant,
            };
            var model = new ModelDatabase.ModelInfo(modelId.Value, 0, $"Evercold {entry.Code} · V{entry.Variant}", 0,
                slot, null) { DataPaths = paths };
            yield return (model, entry.LocalItemId, entry.LocalItemName);
        }
    }

    // Offline verification hook: counts come straight from the embedded registry.
    internal static (int Hair, int Equipment, int Vfx, int Skills, int Monsters) Counts()
    {
        var entries = Entries.Value;
        return (entries.Hair.Length, entries.Equipment.Length, entries.Vfx.Length,
            entries.Skills.Length, entries.Monsters.Length);
    }

    // Skill IDs keep their native action-sheet identity; AAA reads the Action rows from the client.
    internal static IEnumerable<(uint ActionId, string Group, string Name, uint CastTimelineId,
        uint ReleaseTimelineId, uint HitTimelineId)> Skills() =>
        Entries.Value.Skills.Select(skill => (skill.ActionId, skill.Group, skill.Name, skill.CastTimelineId,
            skill.ReleaseTimelineId, skill.HitTimelineId));

    internal static IEnumerable<(int Model, uint Row, uint NameId, string Group, string Name, string ModelPath)> Monsters() =>
        Entries.Value.Monsters.Select(monster =>
            (monster.Model, monster.Row, monster.NameId, monster.Group, monster.Name, monster.ModelPath));
}
