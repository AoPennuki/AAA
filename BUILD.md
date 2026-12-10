# 构建 AAA R40 / Building AAA R40

使用 Windows、.NET 10 SDK 和与国服 7.58 或 7.59 客户端匹配的 Dalamud API 15 SDK。构建默认读取 `%APPDATA%/XIVLauncherCN/addon/Hooks/dev`。分别构建两个版本时，用 `AAA_DALAMUD_SDK` 指向对应 SDK 目录，为各版本指定独立输出目录。

两套 SDK 使用相同源码、UI、默认配置和联机协议。自由世界、地图面板、镜像和骨骼编辑均由同一个发布命令编入。客户端原生调用按对应函数和对象布局验证。

```powershell
./build-r40.ps1 -OutputPath (Join-Path (Get-Location) 'build')
```

编译后根目录 `build/AAA.dll` 是手动安装入口。卫月插件源的 ZIP 使用 `-DalamudInstall` 在另一个目录构建，入口和清单须为 `TimelineRecorder.dll` 与 `TimelineRecorder.json`。HMapSync、镜像服务端和原生网络库的源码与许可见发行标签。

独立联机验收可在构建时指定测试中继。例如将 `wss://qa.example.invalid/` 换成实际的独立 WSS 地址，再执行下列命令。两台游戏电脑使用同一份生成的插件目录，玩家仍只需输入房间码。

```powershell
./build-r40.ps1 -QaRelayEndpoint 'wss://qa.example.invalid/' -OutputPath './validation/network-qa-wss'
```

该选项需要新的输出目录，WSS 证书由操作系统信任库校验。发布构建从项目配置读取正式地址。[当前验收记录](delivery/AAA-FULL-RELEASE-QA.md)

## 3.0.7.5 release builds

The manual asset contains the verified `AAA.dll` from the release source snapshot. The subscription asset uses the same source and SDK with the existing `TimelineRecorder` assembly identity. Both include the default room code in `default-room-code.txt`.

~~~powershell
$roomCode = (Get-Content -Raw ./default-room-code.txt).Trim()
./build-r40.ps1 -OutputPath ./artifacts/manual -QaDefaultRoomCode $roomCode
$codeFile = (Resolve-Path ./default-room-code.txt).Path
$relayFile = (Resolve-Path ./relay-endpoint.txt).Path
dotnet build src/source/TimelineRecorder.csproj -c Release -m:1 -o ./artifacts/dalamud -p:AaaRootDll=false "-p:AaaDefaultRoomCodeFile=$codeFile" "-p:MirrorRelayConfig=$relayFile"
~~~

For the subscription ZIP, include `runtime-input/datachannel.dll` and the same notices and licence files as the manual package.

公开版和上一版采用相同的资源处理。Legacy 纹身用通用图标，历史模型名、骨骼名和补充 VFX 路径表不随包分发。可选模型名称表和骨骼名称表可以放入 AAA 插件配置目录，默认在 `%APPDATA%/XIVLauncherCN/pluginConfigs/TimelineRecorder`。VFX 选择器使用 Brio 现有受支持的路径索引和当前客户端资源。

Use Windows, .NET 10 and the Dalamud API 15 SDK that matches the CN 7.58 or 7.59 client. Set `AAA_DALAMUD_SDK` and give each build its own output directory. The resulting `build/AAA.dll` is the plugin entry. Keep the manifest, dependencies and resources with it.


