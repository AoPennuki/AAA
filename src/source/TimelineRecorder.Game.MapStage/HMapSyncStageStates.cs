// SPDX-License-Identifier: AGPL-3.0-only
// StageHideState data adapted from HMapSync, Services/ZoneLoadService.cs at f62459344c41597ffbf7a7abc8124e595ad4bc84.
// Modified 2026-11-27 for AAA's Chinese UI and loaded-layout checks.

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
namespace Aaa.MapStageP1;

internal sealed record StageHideState(string Name, string Label, IReadOnlyList<string> Assets, int VisibleState);
internal sealed record BuiltInStage(string Lvb, IReadOnlyList<StageHideState> Choices, uint? RequiredTerritory = null,
    uint? RequiredRoot = null, bool ValidatedInGame = false)
{
    private static readonly BuiltInStage[] Catalog =
    [
        // HMapSync ZoneLoadService.BattleHide: only the post-battle prefab, never the city districts.
        new("bg/ex5/01_xkt_x6/twn/x6t1/level/x6t1.lvb",
        [
            new("peaceful", "隐藏灾后布景", ["sgbg_x6t1_q1_qic00"], -1),
        ], RequiredTerritory: 1186, RequiredRoot: 10399297, ValidatedInGame: true),
        new("bg/ex2/02_est_e3/evt/e3e4/level/e3e4.lvb",
        [
            new("carpet-rubble", "破损地毯", ["e3e4_a1_flr01"], 1),
            new("carpet-clean", "完整地毯", ["e3e4_a1_flr02"], 0),
        ]),
        new("bg/ex4/04_uvs_u5/evt/u5e2/level/u5e2.lvb",
        [
            new("event", "剧情场景", ["u5e1_a1_lsa02", "u5e1_a2_lsa03", "u5e1_a2_flor1", "u5e1_a0_gmc01"], 1),
            new("battle", "战斗场景", ["u5e1_a1_flor1"], 0),
        ]),
    ];

    internal static BuiltInStage? Find(string path, uint territory = 0) =>
        Catalog.FirstOrDefault(stage => StringComparer.OrdinalIgnoreCase.Equals(stage.Lvb, path) &&
            (!stage.RequiredTerritory.HasValue || stage.RequiredTerritory == territory));

    internal int Match(string asset)
    {
        for (int i = 0; i < Choices.Count; i++)
            if (Choices[i].Assets.Contains(asset, StringComparer.OrdinalIgnoreCase)) return i;
        return -1;
    }
}
