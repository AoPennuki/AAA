# 第三方来源与许可 / Third-party origins and licences

AAA 3.0.5.0 R39 public preview. Notices in `LICENSES/` apply to the corresponding components. The table records the retained sources and licenses.

| 来源 / Origin | 本工作树中的用途 / Retained use | 许可与处置 / Licence and disposition |
| --- | --- | --- |
| [Brio](https://github.com/Etheirys/Brio/tree/b510c82f60dd5cd0d85b64ef88e33878a6ef496a), recorded 0.8.0.12 | `source/Brio.Upstream/` and AAA adapters for actors, appearance, weapons, motion selection, objects and VFX, plus the pose update hook in BrioActorBoneDriver.cs and the render update bridge in AaaCameraScene.cs from pre-integration AAA 1.0.2.12. See the file headers and THIRD_PARTY_DELTA.md for origins and changes. | GPLv3 text in `LICENSES/Brio-0.8.0.12.txt`. Retained illustration files and path indexes were checked against the pinned upstream tree. `Props.json` matches the upstream data after JSON parsing. |
| [Ktisis](https://github.com/ktisis-tools/Ktisis), recorded 0.4.1.2 | `source/Ktisis.Upstream/ActorGaze.cs`, `WetnessState.cs`, plus gaze and wetness adaptations in AAA. | GPLv3 text in `LICENSES/Ktisis-0.4.1.2.txt`. Keep origin and modification records. |
| [Cammy](https://github.com/UnknownX7/Cammy), v2.1.1.2 | Behavior reference for free movement, turning, input isolation and exit. | The previous source integration was removed from this build. |
| [Hypostasis](https://github.com/UnknownX7/Hypostasis), c230760c | Historical utility dependency of the former camera integration. | The previous source integration was removed from this build. |
| [Anamnesis](https://github.com/imchillin/Anamnesis) | `source/Anamnesis.Upstream/` and adapted appearance/resource paths, world time and character file handling. | MIT notice in `LICENSES/Anamnesis-MIT.txt`. See `THIRD_PARTY_DELTA.md` and file headers. |
| [Dalamud VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor/tree/49012104303caae373ac4b37b385a3affedca472) | PAP/TMB resource metadata reader adaptations and standalone VFX creation and transform handling from 1.9.4.6. See THIRD_PARTY_DELTA.md. | MIT, Michael Kaminsky, 2021. `LICENSES/VFXEditor-MIT.txt`. |
| [Glamourer.Api](https://github.com/Ottermandias/Glamourer.Api), recorded `ea569211a7c3500f2ce0b1b9223df85d8cb85f1a` | Primitive IPC contracts in the appearance interoperability code. | MIT notice in `LICENSES/Glamourer.Api-MIT.txt`. The research ZIP stays outside staged source. |
| [Lumina.Excel](https://github.com/NotAdam/Lumina.Excel/tree/e719c4a2e128f04ca9fdb1a73932867a37fe5c21) | Generated sheet code credited in the headers of `BrioActionTimeline.cs` and `BrioCharaMakeType.cs`. | WTFPL, reproduced in `LICENSES/Lumina.Excel-WTFPL.txt`. |
| [NAudio](https://www.nuget.org/packages/NAudio/2.2.1), 2.2.1 | Reference audio decoding, waveform and Windows output. Seven assemblies in the tested deployment. | MIT notice in `LICENSES/NAudio-2.2.1-MIT.txt`. The runtime carries only the seven NAudio assemblies from the pinned NuGet package. [Corresponding NAudio source](https://github.com/naudio/NAudio/tree/b5d5ff83fd378f046398891fe5cd99426ce44732). |
| [Dalamud and host SDK](https://github.com/goatcorp/Dalamud) | The local SDK provides game host assemblies, bindings and structures. Build references use `DalamudSdkPath`. | The compatible host SDK and its assemblies are provided by the user’s Dalamud installation. See BUILD.md for the SDK path and version used. |
| XcpCam, historical 0.0.5.0 | Earlier builds adapted its cubic helper. 3.0.5.0 uses AAA's symmetric arc weight. See `THIRD_PARTY_DELTA.md`. | Historical attribution only. The local candidate contains the new implementation. |

### 资源与品牌 / Assets and marks

- The public build excludes the Brio copy of `LegacyTattoo.png` and the three historical AAA tables `ModelNameHints.json`, `BoneNames.json`, and `VfxPaths758.json`. The model and bone tables are optional local inputs. See [BUILD.md](BUILD.md).
- Retained Brio file paths and catalogue data identify locally installed assets. All referenced game models and textures are read from the user's client.
- The AAA package icon and generic support cup are project artwork prepared for this distribution. Ko-fi and Afdian remain the destinations of their respective support links. Their marks are the property of their respective owners.
