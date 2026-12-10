# 第三方来源与许可 / Third-party origins and licences

## HY 自由世界验收构建

移植来源为 Hyperborea 提交 `1279c624d15de851c6dc3d374f144bdc858391b6`。原始 BSD-3-Clause 版权和许可证保存在 `LICENSES/Hyperborea-1279c624-BSD-3-Clause.txt`。加载和返场适配见 `source/TimelineRecorder.Game.Hyperborea/`，其中保留上游 `data.yaml`、`festivals.yaml` 和 CGF 的国服地图索引快照。7.58 索引取自 CGF 提交 `d935682eded5ef4fb1849ec633de157939c4e79b` 的 `content/native-territories.json.gz`。索引仅引用用户本机游戏布局。

3.0.5.0 local review. Notices in `LICENSES/` apply to the corresponding components. The version, origin and modification records below support further review.

| 来源 / Origin | 本工作树中的用途 / Retained use | 许可与处置 / Licence and disposition |
| --- | --- | --- |
| [Brio](https://github.com/Etheirys/Brio), recorded 0.8.0.12 | `source/Brio.Upstream/` and AAA adapters for actors, appearance, weapons, motion selection, objects and VFX, plus the pose update hook in BrioActorBoneDriver.cs and the render update bridge in AaaCameraScene.cs from pre-integration AAA 1.0.2.12. See the file headers and THIRD_PARTY_DELTA.md for origins and changes. | GPLv3 text in `LICENSES/Brio-0.8.0.12.txt`. Verify upstream file-level provenance and archived source for distribution, including each retained resource. |
| [Ktisis](https://github.com/ktisis-tools/Ktisis), recorded 0.4.1.2 | `source/Ktisis.Upstream/ActorGaze.cs`, `WetnessState.cs`, plus gaze, wetness, sky, ambient lighting and scene-light controls adapted in AAA. | GPLv3 text in `LICENSES/Ktisis-0.4.1.2.txt`. Keep origin and modification records. |
| Simulant, commit `04e74fe18ecb4b4ddffc5e4b2e9b783acbf83f26` | Local player and battle NPC initialization and allocation lifetime, adapted in `LocalRoomEntityDriver.Simulant.cs`, `LocalRoomEntityDriver.Lifetime.cs` and `LocalRoomEntityRegistry.cs`. | GPL-3.0-only. See `LICENSES/Simulant-GPL-3.0-only.txt` and `LICENSES/Simulant-COPYING.md`. |
| [CombatSimulator, commit 785c115](https://github.com/zysilm/FFXIV-CombatSimulator/commit/785c115c49b5c8afe1b7e1fdd8ae2cd5f246b52e) | Client slot checks, BNpc appearance refresh and deferred weapon loading adapted in `LocalRoomEntityDriver.CombatSimulator.cs`. | MPL-2.0. The file retains the original notice. Licence text in `LICENSES/CombatSimulator-MPL-2.0.txt`. |
| [Cammy](https://github.com/UnknownX7/Cammy), v2.1.1.2 | Behavior reference for free movement, turning, input isolation and exit. | The previous source integration was removed from this build. |
| [Hypostasis](https://github.com/UnknownX7/Hypostasis), c230760c | Historical utility dependency of the former camera integration. | The previous source integration was removed from this build. |
| [Anamnesis](https://github.com/imchillin/Anamnesis) | `source/Anamnesis.Upstream/` and adapted appearance/resource paths, world time and character file handling. | MIT notice in `LICENSES/Anamnesis-MIT.txt`. See `THIRD_PARTY_DELTA.md` and file headers. |
| [Dalamud VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor/tree/49012104303caae373ac4b37b385a3affedca472) | PAP/TMB resource metadata reader adaptations and standalone VFX creation and transform handling from 1.9.4.6. See THIRD_PARTY_DELTA.md. | MIT, Michael Kaminsky, 2021. `LICENSES/VFXEditor-MIT.txt`. |
| [Glamourer.Api](https://github.com/Ottermandias/Glamourer.Api), recorded `ea569211a7c3500f2ce0b1b9223df85d8cb85f1a` | Primitive IPC contracts in the appearance interoperability code. | MIT notice in `LICENSES/Glamourer.Api-MIT.txt`. The research ZIP stays outside staged source. |
| [NAudio](https://www.nuget.org/packages/NAudio/2.2.1), 2.2.1 | Reference audio decoding, waveform and Windows output. Seven assemblies in the tested deployment. | MIT notice in `LICENSES/NAudio-2.2.1-MIT.txt`. Pin and document corresponding package source needs before release. |
| libdatachannel 0.24.8 and libjuice 4fa015bb | Native x64 ICE, DTLS and DataChannel transport in `datachannel.dll`. | The original MPL 2.0 notices are in `LICENSES/`. The QA native source archive contains the build tree and version manifest. |
| usrsctp 6a768c46 and plog 94899e0b | SCTP and logging linked into `datachannel.dll`. | The upstream licence texts are in `LICENSES/`. |
| Mbed TLS 3.6.6 | TLS and cryptographic libraries statically linked into `datachannel.dll`. The build tree enables `MBEDTLS_SSL_DTLS_SRTP`. | The upstream dual-licence text is in `LICENSES/MbedTLS-3.6.6-LICENSE.txt`. The QA native source archive includes the configuration used in the build. |
| [Dalamud and host SDK](https://github.com/goatcorp/Dalamud) | The local SDK provides game host assemblies, bindings and structures. Build references use `DalamudSdkPath`. | Host assemblies are installed by the user. Review the pinned SDK interface and dependency source obligations against the intended distribution. |
| XcpCam, historical 0.0.5.0 | Earlier builds adapted its cubic helper. 3.0.5.0 uses AAA's symmetric arc weight. See `THIRD_PARTY_DELTA.md`. | Historical attribution only. The local candidate contains the new implementation. |

### 资源与品牌 / Assets and marks

Separate review applies to `Brio.Upstream/Images/`, the embedded Brio world catalogs, `ModelNameHints.json`, `VfxPaths758.json` the localized bone-name table, the plugin icon and the original Ko-fi UI image. Some index entries describe proprietary game resources. An index licence does not grant permission to redistribute the models, artwork or content it refers to. Record rights at file level and replace unapproved assets before export. The local staging area preserves these inputs for build compatibility testing.

## R39 地图布景

AAA 主程序集编译 HMapSync 在提交 `f62459344c41597ffbf7a7abc8124e595ad4bc84` 的阶段配置、显隐和恢复逻辑的改编源码。派生文件位于 `source/TimelineRecorder.Game.MapStage`，依 AGPLv3 分发。主项目的其余部分沿用各自原许可。分发包附带对应源码、构建说明、AGPL 与 GPL 全文和上游原件。 [上游提交](https://github.com/Enceladeum/HMapSync/tree/f62459344c41597ffbf7a7abc8124e595ad4bc84) [地图声明](LICENSES/MapStage/NOTICE.md)

## Carpet collision

AAA 3.0.8.2 uses HMapSync's AGPL-3.0 carpet implementation from the same pinned source, including its original HCollider attribution. The embedded source is in HMapSync_FULL_PORT_CN758/Services/CarpetService.cs. AAA hosts the controls and settings, checks collision scene ownership and bounds the static patch trail. See [HMapSync licence](../HMapSync_FULL_PORT_CN758/LICENSE).
