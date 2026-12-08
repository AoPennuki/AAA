# HMapSync 国服原生调用链

完整上游源码保留在固定提交的工作树。移植版已适配 `ZoneLoadService`、`CutsceneStageService` 与调用者。以下调用链已编入独立程序集及隔离 AAA 主程序集。原版宿主激活仍有构造屏障，国服动态调用均为 **NOT RUN**。

| 环节 | 原版和移植源码 | 取证及状态 |
| --- | --- | --- |
| 初始化 | `HMSyncPlugin` → `ZoneLoadService.Initialize` → `Cn758SceneEntries.TryResolveCurrent` | 校验国服 PE、SDK MVID、进程映像、加载入口和预载释放入口。两个 Hook 成对建立，初始化失败时清理。宿主入口的隔离屏障仍生效 |
| 真实阶段和路径阶段 | `CutsceneStageService.LoadStage` → `HMSyncPlugin.DoLoad` → `ZoneLoadService.LoadZone` | 真实 Territory 使用原版区域调用。路径阶段向同一个入口传入 donor 和背景路径 |
| 打开另一套原生图层 | `LoadZone` → `SceneCreationOverride.Invoke` → `loadZoneHook.Original` → 区域设置 | 显式筛选键直接交给原生 LoadZone 的第三个参数，进入原生切换状态。调用前确认原始布局及恢复参数、目标预载归属 |
| 实际场景创建 | `CreateSceneDetour` → `SceneCreationOverride.TryResolve` → `TryPreparePrefetch` → `createSceneHook.Original` | 同线程、路径、区域和筛选键匹配才消费。路径替换保留 donor 参数。带键加载由游戏发送 Territory 0 和选定键。国服冷载为 NOT RUN |
| 场景布置 | `HMSyncPlugin.cs:562–564` → `CutsceneDressingService`、`BgSpawner`、`ColliderSpawner` 和 `LayoutInstanceVisibility` | 模型/共享组的资源就绪路径保留。国服同步调用、碰撞和对象释放均为 NOT RUN |
| 恢复 | `HMSyncPlugin` → `ZoneLoadService.Revert` → 原生区域载入 → `PollHomeRestore` | 重用起始区域的原始筛选键。回到匹配背景、真正生效的筛选键和就绪布局后才恢复角色位置。国服回到原图和原位置均为 NOT RUN |

回归探针验证 34 项入口、参数作用域、预载决策和布局读回行为。`CreateScene` 收到参数后还需要匹配活动布局的路径哈希、区域和筛选键，才能确认收到的是目标布局。国服回调线程、实际新建图层与屏幕画面仍需要隔离运行证据。

本机 `ffxiv_dx11.exe` SHA-256 为 `52042B60631CF2C48851B3AAEE36E9EC4FEDD6D7F2C68F0E9A8C3BEFB0AF9F98`。游戏 `LoadZone` 在 `0x603F09` 直接调用 `0x754910`，与原签名调用点 `0x5C1076` 指向同一入口。该入口在 `0x754942` 调用布局加载器 `0x70D280`。静态证据没有证明加载阶段所有权或恢复顺序。

`0x603DC8` 保存第三个参数至 R15D，`0x603EF0–0x603F09` 将其传给 `CreateScene`，并且只在键为零时使用真实区域 ID。`0x603F0E–0x603F1A` 把真实区域和筛选键写入 `TransitionTerritoryTypeId` / `TransitionTerritoryFilterKey`。`0x603007–0x603018` 提交筛选键到 SDK 的 `CurrentTerritoryFilterKey`。用至福乐土 1073 默认选择、切到 `268557`、回到 `267809` 三组输入执行上述机器码片段，共 29 项机器码检查和 45 项托管检查通过。回放以桩代替 CreateScene 下级执行。实际游戏冷载和回到原图仍为 **NOT RUN**。

游戏发起的隔离阶段切换现在在调用 `LoadZone Original` 前完成已验证的预载清理。预载归属或清理结果不符合校验时，`InvokeNatural` 只调用一次 `LoadZone Original`，使用游戏这次传入的原始筛选键。预载清理成功后使用目标筛选键，继续等待同一次加载里的 `CreateScene` 回调和新布局读回。直接恢复使用原始筛选键。62 项 ABI 与托管检查通过，国服客户端原生执行为 **NOT RUN**。

## 预载布局

`0x70D368–0x70D376` 比较路径哈希和布局 `TerritoryTypeId`（结构偏移 `0x20`）。筛选键在 `0x28`，该分支未比较它。两个筛选阶段都以区域 ID `0` 发起同一个 LVB 时，错误筛选键的预载布局可以被采用。这一点已由 CN 机器码回放重现。`0x70D398` 会把预载写成活动布局，冷载分支则在 `0x70D453` 写入构造结果。托管适配现在从活动布局读回三个字段后才确认切换。

SDK 的 `UnloadPrefetchLayout` 签名唯一指向 `0x754A60`，该入口调用按原生资源键移除布局的 `0x70D910`。候选已把预载清理接入 `CreateScene` 的本次覆盖。清理所需条件包括同路径同区域但筛选键不同、原生注册表中唯一归属、入口与 SDK 一致、未参与节庆图层更新，以及预载与原生三个活动布局槽位均独立。释放后检查预载槽已空及其他槽位一致，再把阶段参数交给原生 `CreateScene`。无法确认安全释放时，本次回调保留游戏原始参数并报告未确认。

22 项机器码回放包含 SDK 释放包装层，证明它按预载布局身份调用下级移除并清空预载槽。回放用 `ret` 代替下级移除函数，没有执行实际析构或图层构造。证据见 `../artifacts/R39_HMAPSYNC_PREFETCH_REPLAY.txt`。国服实机释放、冷载和恢复仍为 **NOT RUN**。

1186 / 276487 下的灾后覆盖使用原版共享组 10399297。1213 / 280670 是战斗阶段。已存在的覆盖显隐由 AAA 旧工具独立提供。该工具的回执不计入冷载验收。

### 主面板即时阶段切换

使用 `-p:IntegrateHMapSync=true -p:HMapSyncImmediateStageQa=true` 生成的主插件接受当前地图的 A、B 等按钮。一次点击在当前框架回调进入 `MapNativeStageQa.Dispatch` → `ZoneLoadService.LoadCurrentMapPhase` → 原版 `CutsceneStageService.LoadStage` → `ZoneLoadService.LoadZone` → `DispatchCurrentMapPhase` → `InvokeZoneOriginal`。SDK 文件及实载入口指纹、地图活动布局、原始选择器、角色身份和预载冲突在派发前核对。原版 LoadZone 调用原生 CreateScene 时，作用域核对背景、区域、筛选键后调用 CreateScene Original。

切换前记录角色位置、朝向和绘制对象身份。所有对象先在框架线程完成预检。随后遵循原版 S320d，在同一次回调里通过游戏对象的 DisableDraw 释放非本地绘制，直接进入区域重建。普通 NPC 和固定物随阶段布局由游戏重建。返回采用原版 S311 的绘制释放顺序。恢复存续玩家绘制前重新比对槽位、对象身份、地址和对象类型。

“跟随游戏”或选择入图时的阶段进入 `ZoneLoadService.Revert`，使用首次切换时保存的真实布局背景与原始筛选键，包括原始零键。回执核对两次原生活动布局、角色位置和朝向。主面板继续核对目标原生图层、场景模型和碰撞状态。玩家主动换地图时，新的原生 LoadZone 使旧请求失效。主插件通过 Dalamud 异步卸载接口等待仍在进行的加载与原始布局恢复，最长 35 秒，随后释放钩子。超时会写入日志。

已通过已安装国服可执行文件的 67 项入口与参数检查，以及实际 QA 程序集的按钮调用关系、原始零键返回和单插件入口检查。详见 `../artifacts/R39_IMMEDIATE_MAP_QA_CN_ABI.txt` 和 `../artifacts/R39_IMMEDIATE_MAP_QA_INTEGRATION.txt`。本补丁的两张地图画面、普通 NPC 重建、碰撞和卸载恢复仍为 **NOT RUN**。

AAA 隔离调用在确认请求后执行 `PrepareNativeStageLoad`，检查镜像是否空闲、恢复布景、释放时间轴和相机状态。准备失败或游戏变更原生键时按原参数调用一次。上游即时调用、加入房间自动加载和跟随加载均经 `BeginCheckedSceneLoad`。它先读回起始布局及恢复键、校验目标和预载，再进入原版隔离会话。`LoadZone` 实际执行前复核同一份条件。三个路径的编译后顺序有 IL 取证，客户端执行为 **NOT RUN**。

即时路径的 `LoadZone` 对显式阶段返回派发已接受，最终结果由 `PollStageConfirmation` 通知。确认核对 `CreateScene` 目标回调、由游戏提交的当前区域和筛选键、已就绪且连续两次相同的活动布局。只有确认后的 `ApplyLoadedScene` 会取新的演员引用并应用阶段状态。房主发布、加入及成员跟随的完成状态均接收同一回调。失败先检查当前活动布局是否稳定，必要时由 `PollFailedStageRecovery` 等待，然后走原版 `Revert` 恢复已保存的原始选择器。国服即时路径和恢复 **NOT RUN**。

九号解决方案战斗验收入口 `/hmst qa-battle1213` 仅编入独立 HMapSync QA 宿主。`TryLoadSolutionNineBattle` 要求已开启隔离单人会话、没有联网或重连、当前为稳定的 `1186 / 276487` 原生布局。它使用 `DoLoad(1213, effectiveFilter: 280670)` → `BeginCheckedSceneLoad` → `ZoneLoadService.LoadZone` → 原生 `LoadZone` → `CreateSceneDetour` → `createSceneHook.Original`。原始参数为 `Territory=1213, Filter=0`，由布局自行选择有效键 `280670`。两次读回必须是同一活动布局，且原始参数与有效键均匹配。`Revert` 保存起始区域、原始筛选键及实际生效的筛选键，并在同一恢复布局上连续核对十帧位置与朝向。实机未通过构造门禁，因此 AAA 面板未开放 C。

无独立区域的剧情背景现在可通过独立 QA 源码的 `/hmst qa-pathphase <e3e4|u5e2> <A|B>` 进入实际加载调用链。仅接受安装资源确认过的背景路径和筛选键。从可恢复的 `1186 / 276487` 原生场景开始，沿用原版选位与 `DoLoad`。`LoadZone Original` 接收临时使用的区域和该阶段的筛选键，同一次 `CreateScene` 回调匹配收到的原路径、原生区域值 0 和筛选键后替换背景。确认要求目标背景、原始键、有效键与活动布局均匹配。路径阶段使用原版几何图层准入规则，并保留原版显隐工具的独立入口。独立宿主的启动屏障仍生效。
