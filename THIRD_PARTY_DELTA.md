# Source reuse additions in 2.0.0.04

**3.0.0.1:** AAA calculates camera arc offsets in `TimelineMath.cs` using the symmetric weight `4 * t * (1 - t)`. This replaces the XcpCam adapter documented below. The historical attribution applies to the earlier builds.

- XcpCam 0.0.5.0, Core/FCurve.cs, private Point Cubic(...): source extraction adapted from Point.Lerp/double to Vector3.Lerp/float in source/XcpCam.Upstream/ArcBezier.cs. Original de Casteljau interpolation sequence retained. Earlier distributions carried the upstream GPL-3.0 notice.
- Existing Anamnesis NopHook retained; AAA in-process MemoryService adds explicit read/write result checks and instruction cache flush. Time signature discovery now resolves copy-relative offsets to the actual module, as Dalamud scan APIs do.
- Brio/Ktisis integration and notices from the frozen baseline remain. AAA 3.0.0.12 replaces the previous camera integration with independently implemented input, camera state and lens math. The view update restores the Brio-derived bridge from the pre-integration AAA 1.0.2.12 source. Original wetness and weather selector files are checked against their upstream hashes.

## 2.0.0.05 additions

- Brio 0.8.0.12 actor allocation/copy/draw lifecycle, appearance parameter assignments, original customization schema/menus/sanitizer and .chara import/export mapping. The source files record upstream origins where applicable. Fourteen files, including BrioHuman.cs and ModelShaderOverride.cs, are byte-identical to the read-only original. Brio GPL-3.0 notice remains included.
- Anamnesis CharacterFile SaveMode/null preservation rules are used for partial .chara imports and extended color sections. Bone scale/pose control is not imported.
- Official Glamourer.Api source archive is preserved for API schema research, not compiled or connected in this candidate: ea569211a7c3500f2ce0b1b9223df85d8cb85f1a, repository https://github.com/Ottermandias/Glamourer.Api (package metadata: MIT). No speculative lock-code/global hook is enabled.

- .05 appearance compatibility: Brio GlamourerService lock/revert algorithms are adapted to AAA's bounded update/unload jobs, with official Glamourer.Api primitive wire contracts. API repository commit ea569211a7c3500f2ce0b1b9223df85d8cb85f1a is preserved in references/Glamourer.Api-main.zip; package metadata declares MIT, author Ottermandias, copyright 2025. API attribution notice added. No Glamourer runtime DLL is bundled.

## Current model/weapon adapters

Original complete Brio FromBNpc, FromENpc and FromNpcEquip bodies are extracted into ActorAppearance.Npc.cs. The source files retain the relevant upstream attribution. Original NpcNames.json is copied byte-for-byte. Model-kind Always branch and independent runtime weapon hide flags are hosted with explicit lazy activation/disposal. Selector subclasses add native 7.58 model-key/TMB filtering without editing original selector code.

## VFXEditor metadata readers

ClientAnimationResourceReader adapts PAP header/name records from PapFile/PapAnimation and C010 path offsets from TmbReader.ReadOffsetString; resource layout follows ActionRowPap.ToPap. Pinned upstream: https://github.com/0ceal0t/Dalamud-VFXEditor/tree/49012104303caae373ac4b37b385a3affedca472 . Copyright 2021 Michael Kaminsky; MIT in LICENSES/VFXEditor-MIT.txt. The original Havok/bone preview and animation construction are not imported. AAA adds current-model SKL_ID resolution, exact motion membership checks, bounded metadata caching and group labels. Brio selector originals remain byte-identical.

AAA's managed Static VFX path adapts the runtime behaviour of VFXEditor [StaticVfx and BaseVfx at 1.9.4.6](https://github.com/0ceal0t/Dalamud-VFXEditor/tree/1.9.4.6/VFXEditor/Interop/Structs/Vfx). It uses the same scheduler pool, native start arguments and native transform commit after start. AAA retains its per-instance readiness, pause, bounded restart and ownership tracking.

## Ktisis facial expression data

`KtisisExpressions758.json` contains all 20 facial expression transform sets used by Ktisis for 18 race/gender model IDs. The values are extracted from Ktisis commit `ae50257292a700cdc813e0c239ece7ec51df56ac`, `Ktisis/Data/Library/Expressions/*.json`. Ktisis is GPL-3.0 and its notice remains in `LICENSES/Ktisis-0.4.1.2.txt`. AAA reads these authored local position, rotation, and scale deltas for the matching human model ID.

## R39 first public preview

The public tree is derived from frozen commit `da510873aec71c85a3dd8b645991b7695150e0ce`. The release excludes the third-party Legacy tattoo texture and the historical model, VFX path, and bone-name tables. The Legacy tattoo uses the selector's generic fallback. The model and bone-name lookups can read user-provided local data. The separate VFX path index was removed from the shared Brio path loader while preserving the Brio world object catalogue. The plugin and support icons use project artwork. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
