# AAA 3.0.5.0 R39

[English](README.md)

AAA 是面向《最终幻想 XIV》的动画编排、角色编辑、镜头控制及游戏内视频拍摄工具。`v3.0.5.0-R39` 是首次公开预览版本，目标环境为国服 7.58 与 Dalamud API 15。

## 功能

- 导演工作区与时间轴，角色动画编排、录制与播放。
- 骨骼姿态、FK、IK、表情、注视与角色编辑。
- 自由相机、镜头关键帧与运镜。
- 世界物体、家具与灯光，工程保存与加载。

## 框架支持

| 项目 | R39 公开预览 |
| --- | --- |
| 游戏客户端 | 《最终幻想 XIV》国服 7.58 |
| 插件框架 | 国服卫月（Dalamud API 15） |
| 源码构建 | Windows、.NET 10 SDK 和国服 Dalamud SDK。发行版使用 Hooks 15.0.4.0 构建。见 [BUILD.md](BUILD.md)。 |

## 安装

### 通过卫月自定义仓库安装

1. 在聊天框输入 `/xlsettings`，打开**实验性**设置。
2. 在**自定义插件仓库**中添加下方地址，勾选启用并保存。

   ```text
   https://raw.githubusercontent.com/AoPennuki/AAA/main/repo.json
   ```

3. 打开**卫月插件列表**，搜索 **AAA** 并点击**安装**。启用后在聊天框输入 `/aaa` 打开插件。

如果此前通过开发插件路径加载过 AAA，请先移除该路径，再切换到仓库安装。[Dalamud 自定义仓库文档](https://dalamud.dev/plugin-publishing/custom-repositories/)

### 手动安装

1. 从 [GitHub Releases](https://github.com/AoPennuki/AAA/releases/tag/v3.0.5.0-R39) 下载运行 ZIP 和 `SHA256SUMS.txt`。在 PowerShell 中运行 `Get-FileHash -Algorithm SHA256 -LiteralPath .\AAA-v3.0.5.0-R39-RUNTIME.zip`，核对运行包哈希。
2. 将运行包完整解压到固定目录，保留 `AAA.dll`、`AAA.json`、依赖 DLL 和 `images/` 的相对位置。
3. 在 Dalamud 中输入 `/xlsettings`，在实验性设置的开发插件路径中添加解压后的 `AAA.dll`，再在插件列表中启用 AAA。加载后输入 `/aaa` 打开 AAA。菜单名称随客户端语言而异。安装方式参见 [Dalamud 开发插件路径说明](https://dalamud.dev/news/#legacy-devplugins-directory-support-removed)。

## 已知问题

- 地图替换与地图阶段、联机与角色镜像、AAA VFX 创建与时间轴编辑暂未开放。旧工程里的 VFX 数据会保留。部分实验功能计划随以后的版本更新陆续恢复。
- 公开包使用客户端可用的模型与动画名称、原始骨骼名和通用 Legacy 纹身图标。可选的本地名称表载入方式见 [BUILD.md](BUILD.md)。
- Release 编译通过，0 错误、530 条警告。冻结发行包离线探针通过，覆盖插件入口、地图与镜像排除、资源排除、本地名称表回退和部分视口轨迹默认值及批量开关行为。该 DLL 的实际国服游戏内验收尚未执行。见 [QA.md](QA.md)。

## 许可证与来源

AAA 按 GPL-3.0 发布。第三方组件适用各自的许可，详见随源码提供的许可证和来源记录。
