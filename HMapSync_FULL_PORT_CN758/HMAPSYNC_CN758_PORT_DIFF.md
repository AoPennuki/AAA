# HMapSync 国服移植差异

上游提交 `f62459344c41597ffbf7a7abc8124e595ad4bc84`。保持原始 Git 工作树干净。隔离树覆盖全部上游文件。84 个跟踪文件与原件哈希相同，4 个跟踪文件有适配改动。原版 68 个 C# 文件和新增 3 个兼容文件均进入编译，10 个上游资源进入程序集。

- `HMSync.csproj` 将默认引用切到国服 Dalamud 15.0.4.0，仍支持通过命令行 `DalamudLibPath` 或环境变量 `AAA_DALAMUD_SDK` 指定 SDK。使用 .NET 10 Release 构建。
- `HMSyncPlugin.cs` 在构造阶段调用新增的 `Compatibility/Cn758RuntimeGate.cs`。该候选拒绝运行，在安装 Hook、配置持久化、启动 relay 或进入地图前停止。通过在游戏进程外调用屏障验证了拒绝行为。当前工程用于构建和源码核对。
- `ZoneLoadService`、`CutsceneStageService`、`World`、网络、同步、Wire、QuestSpoof 和 PacketFilter 均保留原版源码及编译入口。全量迁入已完成，国服运行适配尚未完成。核心原生地址目前只有安装映像静态定位证据。
- `SceneCreationOverride` 把场景参数限定在 `LoadZone Original` 内同线程、同路径和同区域筛选的回调。带键加载使用游戏第三个参数写入原生切换状态，恢复使用初始原生筛选键。缓存命中及提前退出会清理调用作用域。网络传输协议和数据结构保持原样。
- `Cn758SceneEntries` 在原生 Hook 初始化前校验国服映像和入口，`ZoneLoadService` 成对安装与释放 Hook。阶段参数的成功回执还要求活动布局的路径、区域与筛选键匹配。
- `ZoneLoadService.TryPreparePrefetch` 使用匹配 SDK 的游戏预载释放入口处理会复用错误筛选键的预载。入口确认、原生注册表和活动槽位检查限定释放范围。启动屏障仍阻止该代码在游戏中激活。
- 基线保留锁定依赖，Glamourer.Api 2.8.2、MessagePack 2.5.302。构建报告 `NU1902`。联机启用前需处理对应的反序列化依赖公告并复查 wire 兼容。HMS 原有 relay、HDM、Moniker 和其他可选 IPC 的运行均为 NOT RUN。
- AAA 布景隐藏与 HMS 布置/碰撞会接触同一布局。AAA 世界物体/VFX、相机和镜像也在框架更新线程管理其对象。合入前需要验证换景前释放这些拥有者、整段切换中防止重复写入，以及退出后按原所有权恢复。现阶段两套代码没有在同一进程启动。

本地构建命令为 `dotnet build HMSync.csproj -c Release -o ../artifacts/hmapsync-cn758-prefetch-qa`。输出 SHA-256 为 `9C5AEB5049042C014E27A8B51058349D3D8C764B819A5576CB2B8AEBA8842CB0`。

隔离 AAA 通过 `-p:IntegrateHMapSync=true` 直接编译本树的 71 个 C# 文件。单 DLL 模式下，`HMSyncPlugin` 为内部宿主类，沿用构造屏障。AAA 地图高级诊断从主 DLL 的嵌入资源读取上游只读布景目录。地图原生加载、碰撞写入和联机入口尚未接入 AAA 调用路径。单 DLL 证据见相邻 `HMapStageRebuild/R39_HMAPSYNC_AAA_INTEGRATION_QA.md`。

上游版权和 AGPLv3 见同目录的 `LICENSE`。随附完整源码、资源和依赖锁。将来与 GPLv3 AAA 合并分发须提供匹配的组合对应源码，并履行适用的 AGPLv3/GPLv3 第 13 节义务。
