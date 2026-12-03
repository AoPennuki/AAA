# 构建 AAA R40 / Building AAA R40

使用 Windows、.NET 10 SDK 和适配国服 7.59 的 Dalamud API 15 SDK。构建默认读取 `%APPDATA%/XIVLauncherCN/addon/Hooks/dev`，也可以通过 `AAA_DALAMUD_SDK` 指向选定的 Dalamud SDK。

```powershell
./build-r40.ps1 -OutputPath (Join-Path (Get-Location) 'build')
```

编译后根目录 `build/AAA.dll` 是独立运行入口。HMapSync 对应源码和许可、镜像服务端源码、以及原生网络依赖的对应源码随本发行标签提供。

独立联机验收可在构建时指定测试中继。例如将 `wss://qa.example.invalid/` 换成实际的独立 WSS 地址，再执行下列命令。两台游戏电脑使用同一份生成的插件目录，玩家仍只需输入房间码。

```powershell
./build-r40.ps1 -QaRelayEndpoint 'wss://qa.example.invalid/' -OutputPath './validation/network-qa-wss'
```

该选项需要新的输出目录，WSS 证书由操作系统信任库校验。默认发布构建继续从项目配置读取正式地址。真实 FF14 的验收记录格式见 `NETWORK_V2_QA.md`。

公开版和上一版采用相同的资源处理。Legacy 纹身用通用图标，历史模型名、骨骼名和补充 VFX 路径表不随包分发。可选模型名称表和骨骼名称表可以放入 AAA 插件配置目录，默认在 `%APPDATA%/XIVLauncherCN/pluginConfigs/TimelineRecorder`。VFX 选择器使用 Brio 现有受支持的路径索引和当前客户端资源。

Use Windows, .NET 10 and a CN 7.59 compatible Dalamud API 15 SDK. Set `AAA_DALAMUD_SDK` to select a specific SDK directory. The resulting `build/AAA.dll` is the plugin entry. Keep the manifest, dependencies and resources with it.


