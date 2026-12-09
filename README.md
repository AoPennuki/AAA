# AAA-造物主

**3.0.6.8 R41 头部旋转同步更新** · 《最终幻想 XIV》国服游戏内导演、动画与联机创作工具。

AAA 提供自由相机、镜头和演员时间轴、骨骼与外观编辑、世界物体与家具、天气与环境编辑、自由世界和联机房间。完整说明见[功能与验收状态](docs/AAA-FULL-OVERVIEW.md)。

![AAA 3.0.6.4 导演工作区，显示演员、环境面板和时间轴](docs/images/aaa-director-workspace.png)

## 安装

### 国服 7.59 · 卫月 API 15

打开 `/xlsettings` →「测试版功能」→「自定义插件仓库」，加入下面的地址，勾选并保存。打开插件安装器，搜索「AAA」或「造物主」。安装启用后，输入 `/aaa` 打开主界面。

```text
https://raw.githubusercontent.com/AoPennuki/AAA/main/repo.json
```

### 国服 7.58 / 7.59 · 手动安装

从 [3.0.6.8 发布页](https://github.com/AoPennuki/AAA/releases/tag/v3.0.6.8-R41) 下载对应客户端的 `CN758-QA.zip` 或 `CN759-QA.zip`，完整解压，再将根目录 `AAA.dll` 加入卫月开发插件。切换安装方式前先停用旧入口，避免同一客户端加载两份 AAA。

房间只显示与客户端当前已加载布局匹配的演员和场景。副本观战及房间内前往房主区域的入口暂停开放。国服游戏内双端验收为 **NOT RUN**。[当前验收记录](delivery/R41-3.0.6.8-HEAD-ROTATION.zh-CN.md)

## 历史版本

| 版本 | 源码 | 下载 |
| --- | --- | --- |
| R41 3.0.6.7 | [源码](https://github.com/AoPennuki/AAA/tree/v3.0.6.7-R41) | [发布包](https://github.com/AoPennuki/AAA/releases/tag/v3.0.6.7-R41) |
| R41 3.0.6.4 | [源码](https://github.com/AoPennuki/AAA/tree/v3.0.6.4-R41) | [发布包](https://github.com/AoPennuki/AAA/releases/tag/v3.0.6.4-R41) |
| R40 3.0.6.3 | [源码预览](https://github.com/AoPennuki/AAA/tree/release/3.0.6.3) | 源码标签 |
| R40 3.0.6.2 | [历史分支](https://github.com/AoPennuki/AAA/tree/release/3.0.6.2) | [发布包](https://github.com/AoPennuki/AAA/releases/tag/v3.0.6.2-R40) |
| R40 3.0.5.3 | [历史分支](https://github.com/AoPennuki/AAA/tree/release/r40-3.0.5.3) | [发布包](https://github.com/AoPennuki/AAA/releases/tag/v3.0.5.3-R40) |
| R40 3.0.5.1 | [历史分支](https://github.com/AoPennuki/AAA/tree/release/r40-3.0.5.1) · [断线保留修订](https://github.com/AoPennuki/AAA/tree/release/r40-3.0.5.1-room-retain) | [发布包](https://github.com/AoPennuki/AAA/releases/tag/v3.0.5.1-R40) · [断线保留修订](https://github.com/AoPennuki/AAA/releases/tag/v3.0.5.1-R40-room-retain) |
| R39 3.0.5.0 | [历史分支](https://github.com/AoPennuki/AAA/tree/history/r39-3.0.5.0) | [发布包](https://github.com/AoPennuki/AAA/releases/tag/v3.0.5.0-R39) |

[构建说明](BUILD.md) · [项目许可证](LICENSE) · [第三方来源、声明与许可](src/THIRD_PARTY_NOTICES.md)
