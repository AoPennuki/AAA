# 构建 AAA 3.0.5.0 R39 / Building AAA 3.0.5.0 R39

## 环境 / Requirements

使用 Windows、.NET 10 SDK 和国服 7.58 兼容的 Dalamud API 15 SDK。默认 SDK 路径为 `%APPDATA%/XIVLauncherCN/addon/Hooks/15.0.4.0`。通过 `AAA_DALAMUD_SDK` 指定其他兼容路径。项目通过 NuGet 安装固定版本的 NAudio 2.2.1。

Use Windows, the .NET 10 SDK, and a Dalamud API 15 SDK compatible with the Chinese 7.58 client. The default SDK path is `%APPDATA%/XIVLauncherCN/addon/Hooks/15.0.4.0`. Set `AAA_DALAMUD_SDK` to use another compatible SDK location. NuGet restores the pinned NAudio 2.2.1 dependency. [NAudio 2.2.1 package](https://www.nuget.org/packages/NAudio/2.2.1)

## 编译与离线检查 / Build and offline check

在源码根目录打开 PowerShell，将示例路径改为本机 SDK 路径。`out/AAA.dll` 是插件入口，保留旁边的依赖及资源。

Open PowerShell at the source root and replace the example path with your SDK path. The plugin entry point is `out/AAA.dll`. Keep the dependencies and assets next to it.

```powershell
$env:AAA_DALAMUD_SDK = 'D:/path/to/Dalamud/Hooks/15.0.4.0'
dotnet build source/TimelineRecorder.csproj -c Release -o out
dotnet run --project tests/FrozenDistributionProbe/FrozenDistributionProbe.csproj -c Release -- out $env:AAA_DALAMUD_SDK
```

测试范围及已记录结果见 [QA.md](QA.md)。第三方软件的许可和源码来源见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

See [QA.md](QA.md) for recorded results and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for third-party licensing and source information.

## 可选本地名称表 / Optional local name tables

将你有权使用的 `ModelNameHints.json` 或 `BoneNames.json` 放入 Dalamud 的 AAA 插件配置目录，然后重新加载插件。国服启动器的默认位置通常为 `%APPDATA%/XIVLauncherCN/pluginConfigs/TimelineRecorder`。缺少名称表也可以使用插件。公开版依赖客户端已有名称和骨骼原始标识作为回退。

Place your own authorized `ModelNameHints.json` or `BoneNames.json` in the Dalamud configuration directory for AAA, then reload the plugin. The usual Chinese launcher path is `%APPDATA%/XIVLauncherCN/pluginConfigs/TimelineRecorder`. Both files are optional. AAA falls back to available client names and original bone identifiers.

- `ModelNameHints.json` accepts the existing AAA export format, with optional `Models`, `BattleNpcs`, and `Animations` arrays.
- `BoneNames.json` maps bone identifiers to arrays of Chinese, English, and Japanese labels in that order. Missing values fall back to the original identifiers.
