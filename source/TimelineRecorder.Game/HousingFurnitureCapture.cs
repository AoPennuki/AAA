#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using Brio.Resources;
using FFXIVClientStructs.FFXIV.Client.Game;
using LuminaFurniture = Lumina.Excel.Sheets.HousingFurniture;

namespace TimelineRecorder.Game;

internal static class HousingFurnitureCapture
{
    internal sealed record Item(string Name, string Path, Vector3 Position, Quaternion Rotation);

    internal static unsafe IReadOnlyList<Item> ReadIndoor(out int omitted)
    {
        omitted = 0;
        if (HousingManager.Addresses.Instance.Value == 0 || HousingManager.Addresses.GetFurnitureManager.Value == 0)
            return [];
        var housing = HousingManager.Instance();
        if (housing == null || housing->IndoorTerritory == null || (void*)housing->IndoorTerritory != housing->CurrentTerritory)
            return [];
        var manager = housing->GetFurnitureManager();
        if (manager == null) return [];
        var data = GameDataProvider.Instance;
        var sheet = data.GetExcelSheet<LuminaFurniture>();
        var found = new List<Item>();
        var seen = new HashSet<int>();
        foreach (var pointer in manager->FurnitureVector)
        {
            var furniture = pointer.Value;
            if (furniture == null || furniture->Id == 0 || furniture->Index < 0 || !seen.Add(furniture->Index)) continue;
            Vector3 position = furniture->Position;
            if (!Timeline.ActorRootKeyframe.IsFinitePosition(position) || !float.IsFinite(furniture->Rotation) ||
                !sheet.TryGetRow(furniture->Id | 0x20000u, out var row) ||
                data.FurnitureDatabase.GetByModelKey(row.ModelKey, indoors: true) is not { } resource ||
                !data.FileExists(resource.GetPath()))
            {
                omitted++;
                continue;
            }
            found.Add(new(resource.Name, resource.GetPath(), position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, furniture->Rotation)));
        }
        return found;
    }
}
