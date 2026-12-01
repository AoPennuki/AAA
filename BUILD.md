# 构建 AAA 3.0.5.3 R40 / Building AAA 3.0.5.3 R40

使用 Windows、.NET 10 SDK 和适配国服 7.58 的 Dalamud API 15 SDK。默认位置是本机的 `%APPDATA%/XIVLauncherCN/addon/Hooks/15.0.4.0`。可在 PowerShell 设置 `AAA_DALAMUD_SDK` 指向兼容 SDK。SDK 由 Dalamud 提供。

```powershell
./build-r40.ps1 -OutputPath (Join-Path (Get-Location) 'build')
```

编译后根目录 `build/AAA.dll` 是独立运行入口。HMapSync 对应源码和许可、镜像服务端源码、以及原生网络依赖的对应源码随本发行标签提供。

公开版和上一版采用相同的资源处理。Legacy 纹身用通用图标，历史模型名、骨骼名和补充 VFX 路径表不随包分发。可选模型名称表和骨骼名称表可以放入 AAA 插件配置目录，默认在 `%APPDATA%/XIVLauncherCN/pluginConfigs/TimelineRecorder`。VFX 选择器使用 Brio 现有受支持的路径索引和当前客户端资源。

Use Windows, .NET 10 and a CN 7.58 compatible Dalamud API 15 SDK. In PowerShell set `AAA_DALAMUD_SDK` if the SDK is installed outside the default directory. The resulting `build/AAA.dll` is the plugin entry. Keep the manifest, dependencies and resources with it.


