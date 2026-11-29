// Indoor light transition adapted from Ktisis HousingDataService, ae50257292a700cdc813e0c239ece7ec51df56ac.
#nullable enable
using System;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class KtisisEnvironmentDriver
{
    private readonly record struct IndoorScene(nint Territory, nint Layout, uint Zone);
    private sealed record IndoorLightOverride(IndoorScene Scene, float OriginalTarget, float Target);
    private IndoorLightOverride? indoorLight;

    private IndoorScene? ReadIndoorScene()
    {
        if (!client.IsLoggedIn || HousingManager.Addresses.Instance.Value == 0 ||
            LayoutWorld.Addresses.Instance.Value == 0) return null;
        var housing = HousingManager.Instance();
        var world = LayoutWorld.Instance();
        if (housing == null || world == null || housing->IndoorTerritory == null ||
            (void*)housing->IndoorTerritory != housing->CurrentTerritory) return null;
        var layout = world->ActiveLayout;
        if (layout == null || layout == world->PrefetchLayout || layout->InitState != 7 || layout->InsideFestivalTransitionLayerUpdate)
            return null;
        return new((nint)housing->IndoorTerritory, (nint)layout, client.TerritoryType);
    }

    private float? ReadIndoorBrightness()
    {
        if (ReadIndoorScene() is not { } scene) return null;
        float value = ((IndoorTerritory*)scene.Territory)->BrightnessTarget;
        return WorldEnvironment.InRange(value, 0, 1) ? value : null;
    }

    private void ApplyIndoorBrightness(float? value)
    {
        if (value is not { } target) { RestoreIndoorBrightness(); return; }
        if (ReadIndoorScene() is not { } scene) { indoorLight = null; return; }
        var indoor = (IndoorTerritory*)scene.Territory;
        float original = indoor->BrightnessTarget;
        if (!WorldEnvironment.InRange(original, 0, 1) || !WorldEnvironment.InRange(indoor->BrightnessCurrent, 0, 1)) return;
        if (indoorLight is { } previous && previous.Scene == scene && original == previous.Target)
        {
            if (previous.Target == target) return;
            original = previous.OriginalTarget;
        }
        indoorLight = new(scene, original, target);
        SetIndoorTarget(indoor, target);
    }

    private void RestoreIndoorBrightness()
    {
        if (indoorLight is not { } previous) return;
        indoorLight = null;
        if (ReadIndoorScene() != previous.Scene) return;
        var indoor = (IndoorTerritory*)previous.Scene.Territory;
        if (indoor->BrightnessTarget == previous.Target && WorldEnvironment.InRange(indoor->BrightnessCurrent, 0, 1))
            SetIndoorTarget(indoor, previous.OriginalTarget);
    }

    private static void SetIndoorTarget(IndoorTerritory* indoor, float target)
    {
        float difference = target - indoor->BrightnessCurrent;
        indoor->BrightnessTarget = target;
        indoor->BrightnessTransitionSpeed = difference;
        indoor->IsBrightnessTransitioning = MathF.Abs(difference) > .0001f;
    }
}
