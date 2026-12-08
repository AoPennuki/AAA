#nullable enable
using System;
using System.Collections.Generic;
using Brio.Game.WorldObjects;
using Brio.Game.WorldObjects.Objects;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public unsafe sealed partial class BrioSceneObjectDriver
{
    private sealed record MaterialPauseSwap(WorldObject World, bool Pause, long Started);
    private readonly List<WorldObject> abandonedMaterialSwaps = [];
    private EtheirysMaterialPause? etheirysPause;

    internal void ConfigureEtheirysMaterialPause(IDalamudPluginInterface plugin, IDataManager data) =>
        etheirysPause = new(plugin, data, log);

    internal (bool Paused, bool Loading, string? Error)? ReadEtheirysMaterialPause(string id)
    {
        lock (gate)
            return objects.TryGetValue(id, out var owned)
                ? (owned.MaterialPaused, owned.MaterialSwap != null, owned.MaterialPauseError)
                : null;
    }

    internal void ToggleEtheirysMaterialPause(SceneObjectEntry entry)
    {
        if (!EtheirysAssets.CanPause(entry)) return;
        lock (gate)
        {
            if (!objects.TryGetValue(entry.Id, out var owned) || owned.MaterialSwap != null ||
                owned.World is not WorldObject original || !original.IsValid ||
                !string.Equals(owned.Path, entry.Path, StringComparison.OrdinalIgnoreCase)) return;

            owned.MaterialPauseError = null;
            bool pause = !owned.MaterialPaused;
            if (pause)
            {
                if (etheirysPause == null)
                {
                    owned.MaterialPauseError = "亚伊太利斯的暂停材质接口不可用。";
                    return;
                }
                if (!etheirysPause.TryPrepare(out var error))
                {
                    owned.MaterialPauseError = error;
                    return;
                }
            }

            WorldObject? candidate = null;
            try
            {
                var transform = original.GetTransform();
                candidate = original switch
                {
                    BGOObject => new BGOObject(pause ? EtheirysAssets.PausedModel : EtheirysAssets.Model, transform, prepareHidden: true),
                    FurnitureObject => new FurnitureObject(pause ? EtheirysAssets.PausedGroup : EtheirysAssets.Group, sgl!, transform),
                    _ => null,
                };
                if (candidate is not { IsValid: true })
                {
                    candidate?.Dispose();
                    owned.MaterialPauseError = "无法创建亚伊太利斯的待切换实例。";
                    return;
                }
                candidate.IsVisible = false;
                vfx!.ObserveSceneDestructor(candidate.Address);
                owned.MaterialSwap = new(candidate, pause, Environment.TickCount64);
            }
            catch (Exception error)
            {
                candidate?.Dispose();
                owned.MaterialPauseError = error.Message;
                log.Warning(error, "Could not create the staged Etheirys material instance");
            }
        }
    }

    private void UpdateMaterialSwap(Owned owned)
    {
        lock (gate)
        {
            if (objects.GetValueOrDefault(owned.Id) != owned || owned.MaterialSwap is not { } swap) return;
            var candidate = swap.World;
            if (!candidate.IsValid || WorldModelAssembly.SceneResource(candidate) is >= 9 and <= 13 ||
                Environment.TickCount64 - swap.Started >= 5000)
            {
                owned.MaterialPauseError = "等待亚伊太利斯的材质切换失败，已保留当前实例。";
                ReleaseMaterialSwap(owned);
                return;
            }

            if (candidate is BGOObject model && !model.IsModelReady) return;
            if (candidate is FurnitureObject furniture)
            {
                if (!furniture.IsReady()) return;
                furniture.PrepareSceneProp();
                if (owned.World is FurnitureObject original)
                {
                    furniture.SetTransparency(original.Transparency);
                    if (original.IsCustomColor) furniture.SetCustomColor(original.CustomColor);
                    else furniture.SetStain(original.StainID);
                }
                if (owned.MaterialPartFrames is { } frames && !furniture.ApplyModelParts(frames)) return;
            }

            var previous = owned.World;
            owned.MaterialSwap = null;
            owned.MaterialPaused = swap.Pause;
            owned.World = candidate;
            owned.AppliedTransform = false;
            previous?.Dispose();
            TryApply(owned.Id, owned.Last);
        }
    }

    private static void ReleaseMaterialSwap(Owned owned)
    {
        var candidate = owned.MaterialSwap?.World;
        owned.MaterialSwap = null;
        candidate?.Dispose();
    }

    private void AbandonMaterialSwap(Owned owned)
    {
        if (owned.MaterialSwap is not { } swap) return;
        owned.MaterialSwap = null;
        abandonedMaterialSwaps.Add(swap.World);
    }

    private bool ForgetAbandonedMaterialSwap(nint address)
    {
        var index = abandonedMaterialSwaps.FindIndex(world => world.Address == address);
        if (index < 0) return false;
        ForgetWorld(abandonedMaterialSwaps[index]);
        abandonedMaterialSwaps.RemoveAt(index);
        return true;
    }

    private void ReleaseAbandonedMaterialSwaps()
    {
        lock (gate)
        {
            while (abandonedMaterialSwaps.Count > 0)
            {
                var index = abandonedMaterialSwaps.Count - 1;
                var candidate = abandonedMaterialSwaps[index];
                abandonedMaterialSwaps.RemoveAt(index);
                candidate.Dispose();
            }
        }
    }
}
