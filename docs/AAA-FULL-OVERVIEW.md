# AAA-造物主完整版

AAA 是面向《最终幻想 XIV》国服的游戏内导演工具。可以编辑场景与演员，录制镜头、动作和环境变化，并通过联机房间共同编排。本文对应程序集 3.0.6.4 的完整功能发布候选。

## 功能

| 工作区 | 已接入的功能 |
| --- | --- |
| 导演与时间轴 | 自由相机与镜头关键帧、轨道曲线、演员根位移、动作和骨骼轨道、群体回放、循环、整轨复制与场景工程存取。 |
| 演员 | 原有摄影演员及本地原生载体、装备和染色、捏脸、模型搜索、表情、注视与姿态编辑。外观重绘超时时可恢复上次有效外观。 |
| 场景 | 世界物体、家具、原版共享组与地图组合、部件编辑、资源搜索、收藏和预览。 |
| 环境 | 天气、时间、天空、雾、灯光、水面、VFX 与环境关键帧。随完整解压目录提供 Ktisis 集成所需的运行文件。 |
| 自由世界 | 中文地图目录与搜索、跨图与返场、地面和飞行移动、跳跃参数、无碰撞、坐骑管理。场景加载与原生行为取决于当前场景和实际解析到的客户端接口。 |
| 联机 | V3 中继、房间码、成员权限、演员与布景同步、时间轴传输、重连及可选直连。服务端支持使用场景预设启动无头房主。 |
| 资源 | 对应客户端已安装资源的模型、地图组合及 Evercold 扩展索引。 |

房间配置为 240 位成员，V3 订阅的默认值为 240，可配最高 512。连接数配置默认为 4096，可配最高 8192。扩展演员房间的记录额度为 192 个主记录加最多 48 个协作记录。这些是配置与源码额度，国服 240 个原生单位实机负载仍需验收。

## 安装和构建

完整解压与客户端匹配的运行包，在卫月开发插件设置中添加根目录的 `AAA.dll`。启用后输入 `/aaa`。保留同级清单、资源及依赖。切换版本时先停用旧入口，保留旧包与场景工程用于回退。

在 Windows 使用 .NET 10 和对应国服的 Dalamud API 15 SDK。`AAA_DALAMUD_SDK` 指向 SDK 目录，两个 SDK 构建使用独立输出目录。

```powershell
./build-r40.ps1 -OutputPath ./artifacts/AAA-full
```

卫月插件源使用 `./build-r40.ps1 -DalamudInstall -OutputPath ./artifacts/AAA-install` 生成的 `TimelineRecorder.dll` 和同名清单，匹配插件的 `InternalName`。

可通过以下命令构建配套服务端。无头房主读取 `Headless:PresetDirectory` 指向的场景预设文件夹，房间目录为 `/headless/rooms`。实际场景预设可在游戏内通过 `/aaaworldpreset <路径>` 导出。

```powershell
dotnet publish src/mirror-server/ActorMirrorRelay.csproj -c Release -r linux-x64 --self-contained false
```

## 当前验收边界

- 7.58 与 7.59 的 Release 构建和本机 V3 房间探针已运行。原生功能以各客户端实际画面和清理结果验收。
- 普通跳跃的空中水平倍率仍未解决。移除了导致半空反复起跳的逐帧额外位移，游戏内复核为 **NOT RUN**。
- AOI 网格已实现，完整版普通房间的实际投递仍未接入。
- 双客户端游戏内互见、无头房间的场景播放、240 原生单位负载为 **NOT RUN**。`/aaaspawnstress 240 16` 用于游戏内分批生成和清理验证。

## 源码入口

| 路径 | 内容 |
| --- | --- |
| `src/source/TimelineRecorder/Plugin.cs` | 插件启动、命令和生命周期。 |
| `src/source/TimelineRecorder.Game.Hyperborea/` | 自由世界与场景接管、地图、移动、飞行、返场和坐骑。 |
| `src/source/TimelineRecorder.Recording/`、`TimelineRecorder.Timeline/`、`TimelineRecorder.Ui/` | 导演逻辑、工程和关键帧模型、工作区界面。 |
| `src/source/TimelineRecorder.Mirror/`、`src/mirror-aaa/`、`src/mirror-client/` | 房间接入、发布订阅、角色与工程同步。 |
| `src/mirror-transport/`、`src/mirror-server/`、`src/mirror-star/` | 协议、配套中继与直连传输。 |
| `src/tests/` | 镜像回放、房间协议和原生接口探针。 |

[构建说明](../BUILD.md) · [第三方来源与许可证](../src/THIRD_PARTY_NOTICES.md) · [移植记录](../src/THIRD_PARTY_DELTA.md)
