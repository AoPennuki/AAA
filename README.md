# AAA 3.0.5.0 R39

[简体中文](#简体中文) · [English](#english)

## 简体中文

AAA 是面向《最终幻想 XIV》的动画编排、角色编辑、镜头控制及游戏内视频拍摄工具。`v3.0.5.0-R39` 是首次公开预览版本，目标环境为国服 7.58 与 Dalamud API 15。

### 功能

- 导演工作区与时间轴，角色动画编排、录制与播放。
- 骨骼姿态、FK、IK、表情、注视与角色编辑。
- 自由相机、镜头关键帧与运镜。
- 世界物体、家具与灯光，工程保存与加载。

### 安装

1. 从 [GitHub Releases](https://github.com/AoPennuki/AAA/releases/tag/v3.0.5.0-R39) 下载运行 ZIP 和 `SHA256SUMS.txt`。在 PowerShell 中运行 `Get-FileHash -Algorithm SHA256 -LiteralPath .\AAA-v3.0.5.0-R39-RUNTIME.zip`，核对运行包哈希。
2. 将运行包完整解压到固定目录，保留 `AAA.dll`、`AAA.json`、依赖 DLL 和 `images/` 的相对位置。
3. 在 Dalamud 中输入 `/xlsettings`，在实验性设置的开发插件路径中添加解压后的 `AAA.dll`，再在插件列表中启用 AAA。加载后输入 `/aaa` 打开 AAA。菜单名称随客户端语言而异。安装方式参见 [Dalamud 开发插件路径说明](https://dalamud.dev/news/#legacy-devplugins-directory-support-removed)。

### 构建与已知问题

- 构建使用 Windows、.NET 10 SDK 和国服兼容的 Dalamud API 15 SDK。完整命令见 [BUILD.md](BUILD.md)。
- 地图替换与地图阶段、联机与角色镜像、AAA VFX 创建与时间轴编辑暂未开放。旧工程里的 VFX 数据会保留。部分实验功能计划随以后的版本更新陆续恢复。
- 公开包使用客户端可用的模型与动画名称、原始骨骼名和通用 Legacy 纹身图标。可选的本地名称表载入方式见 [BUILD.md](BUILD.md)。
- Release 编译通过，0 错误、530 条警告。冻结发行包离线探针通过，覆盖插件入口、地图与镜像排除、资源排除、本地名称表回退和部分视口轨迹默认值及批量开关行为。该 DLL 的实际国服游戏内验收尚未执行。见 [QA.md](QA.md)。

## English

AAA is an animation, actor editing, camera control, and in-game filmmaking tool for Final Fantasy XIV. `v3.0.5.0-R39` is the first public preview and targets the Chinese client 7.58 with Dalamud API 15.

### Features

- Director workspace and timeline, with actor animation, recording, and playback.
- Bone posing, FK, IK, facial expressions, gaze, and actor editing.
- Free camera, camera keyframes, and camera moves.
- World objects, furniture, lighting, and project save and load.

### Installation

1. Download the runtime ZIP and `SHA256SUMS.txt` from [GitHub Releases](https://github.com/AoPennuki/AAA/releases/tag/v3.0.5.0-R39). Run `Get-FileHash -Algorithm SHA256 -LiteralPath .\AAA-v3.0.5.0-R39-RUNTIME.zip` in PowerShell and compare the hash.
2. Extract the entire runtime ZIP to a permanent folder. Keep `AAA.dll`, `AAA.json`, the dependency DLLs, and `images/` in their original relative locations.
3. In Dalamud, enter `/xlsettings`, open the experimental settings, and add the extracted `AAA.dll` to the dev plugin locations. Enable AAA in the plugin list and enter `/aaa` to open it. Menu names depend on the client language. See the [Dalamud dev plugin path instructions](https://dalamud.dev/news/#legacy-devplugins-directory-support-removed).

### Build and known issues

- Build with Windows, the .NET 10 SDK, and a Dalamud API 15 SDK compatible with the Chinese client. See [BUILD.md](BUILD.md) for commands.
- Map replacement and stages, multiplayer and actor mirroring, and AAA VFX creation and timeline editing are temporarily unavailable. Existing project VFX data is retained. Experimental features are planned to return in future updates.
- The public build uses available client model and animation names, original bone names, and a generic Legacy tattoo icon. See [BUILD.md](BUILD.md) for optional local name tables.
- The Release build passed with 0 errors and 530 warnings. The offline distribution probe passed. It covered the plugin entry point, the exclusion of maps and mirroring, release resources, local reference fallback, viewport path defaults, and bulk toggle behavior. This exact DLL has yet to undergo in-game acceptance testing on the Chinese client. See [QA.md](QA.md).

## 许可证与来源 / License and provenance

AAA 按 GPL-3.0 发布。第三方组件适用各自的许可，详见随源码提供的许可证和来源记录。

AAA is licensed under GPL-3.0. Third-party components are subject to their respective licenses. See [LICENSE](LICENSE), [LICENSES](LICENSES), [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md), and [THIRD_PARTY_DELTA.md](THIRD_PARTY_DELTA.md).
