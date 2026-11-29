// SPDX-License-Identifier: AGPL-3.0-only
// Ported from HMapSync Services/CutsceneStageService.cs LoadStage and
// Services/ZoneLoadService.cs CreateSceneDetour, f62459344c41597ffbf7a7abc8124e595ad4bc84.
// Modified 2026-11-27: describe a single scene request without an implicit native reload.
#nullable enable
using System;

namespace Aaa.MapStageRebuild;

internal static class HmsSceneLoadPlan
{
    internal readonly record struct Destination(uint TerritoryId, string? Background);
    internal readonly record struct Request(uint LoaderTerritory, string? PendingBackground);

    // A real TerritoryType loads directly. A path-only scene uses the approved donor
    // loader and replaces the background during its CreateScene call.
    internal static Request LoadStage(Destination stage, uint donor)
    {
        if (stage.TerritoryId != 0) return new(stage.TerritoryId, null);
        if (donor == 0 || string.IsNullOrWhiteSpace(stage.Background))
            throw new ArgumentException("A path-only stage must have a donor layout.");
        return new(donor, stage.Background);
    }
}

