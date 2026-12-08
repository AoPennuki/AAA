# 第三方声明

## HMapSync

- 上游 https://github.com/Enceladeum/HMapSync
- 选定提交 `f62459344c41597ffbf7a7abc8124e595ad4bc84`
- 作者和版权见上游文件及提交记录。上游许可证全文为 `HMapSync-f624593/LICENSE`，适用 AGPLv3。
- 原样归档 `World/LayoutInstanceVisibility.cs`。保留 `Services/ZoneLoadService.cs` 中此处实际采用的阶段和灾后覆盖数据摘录。
- AAA 于 2026-11-27 修改。移植范围为已加载布局的阶段匹配、实例显隐、分通道保存与恢复、兼容叶实例的碰撞同步。AAA 适配增加了版本、ABI、活动布局、实际对象身份和写后复核。派生源码保留 AGPLv3 文件标识。

原样归档 SHA-256

- `LICENSE` `0D96A4FF68AD6D4B6F1F30F713B18D5184912BA8DD389F86AA7710DB079ABCB0`
- `World/LayoutInstanceVisibility.cs` `545548AE27677EB5E3202E9B735E520A432464697F00FBB1559398DF539AFD8D`

## AAA

AAA 原有源码维持原授权，GPLv3 文本见 `GPL-3.0.txt`。组合候选随附构建所需的对应源码及构建说明。有关组合和网络交互，适用对应许可证第 13 节。本预览插件不提供网络远程交互入口。

Hyperborea 作为节庆机制参考。本候选没有编译或分发 Hyperborea 源码，节庆原生适配器未挂到隔离预览入口。

## 地图重建使用的上游原件

新增原样归档 `World/BgSpawner.cs`、`World/ColliderSpawner.cs`、`Services/ZoneLoadService.cs`、`Services/CutsceneStageService.cs`、`Features/CutsceneDressing/CutsceneDressingService.cs`、`x6t1.debris-hide.txt` 与 `y6t1.debris-hide.txt`，提交同上。`x6t1.debris-hide.txt` 以原始内容嵌入。新的 `TimelineRecorder.Game.HMapStageRebuild` 中直接移植的函数保留 AGPLv3 标识和出处。其余归档原件用于对照。
