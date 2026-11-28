# AAA 3.0.5.0 R39

[简体中文](README.zh-CN.md)

AAA is an animation, actor editing, camera control, and in-game filmmaking tool for Final Fantasy XIV. `v3.0.5.0-R39` is the first public preview and targets the Chinese client 7.58 with Dalamud API 15.

## Features

- Director workspace and timeline, with actor animation, recording, and playback.
- Bone posing, FK, IK, facial expressions, gaze, and actor editing.
- Free camera, camera keyframes, and camera moves.
- World objects, furniture, lighting, and project save and load.

## Framework support

| Component | R39 public preview |
| --- | --- |
| Game client | Final Fantasy XIV China 7.58 |
| Plugin framework | Dalamud API 15 for the Chinese client |
| Building from source | Windows, .NET 10 SDK, and the CN Dalamud SDK. The release was built with Hooks 15.0.4.0. See [BUILD.md](BUILD.md). |

## Installation

### Dalamud custom repository

1. Enter `/xlsettings` in chat and open **Experimental**.
2. Under **Custom Plugin Repositories**, add the AAA repository below, enable it, and save your settings.

   ```text
   https://raw.githubusercontent.com/AoPennuki/AAA/main/repo.json
   ```

3. Open **Dalamud Plugins**, search for **AAA**, and select **Install**. After enabling the plugin, enter `/aaa` in chat to open it.

If you previously added AAA under **Dev Plugin Locations**, remove that entry before switching to the repository installation. [Dalamud custom repository documentation](https://dalamud.dev/plugin-publishing/custom-repositories/)

### Manual installation

1. Download the runtime ZIP and `SHA256SUMS.txt` from [GitHub Releases](https://github.com/AoPennuki/AAA/releases/tag/v3.0.5.0-R39). Run `Get-FileHash -Algorithm SHA256 -LiteralPath .\AAA-v3.0.5.0-R39-RUNTIME.zip` in PowerShell and compare the hash.
2. Extract the entire runtime ZIP to a permanent folder. Keep `AAA.dll`, `AAA.json`, the dependency DLLs, and `images/` in their original relative locations.
3. In Dalamud, enter `/xlsettings`, open the experimental settings, and add the extracted `AAA.dll` to the dev plugin locations. Enable AAA in the plugin list and enter `/aaa` to open it. Menu names depend on the client language. See the [Dalamud dev plugin path instructions](https://dalamud.dev/news/#legacy-devplugins-directory-support-removed).

## Known issues

- Map replacement and stages, multiplayer and actor mirroring, and AAA VFX creation and timeline editing are temporarily unavailable. Existing project VFX data is retained. Experimental features are planned to return in future updates.
- The public build uses available client model and animation names, original bone names, and a generic Legacy tattoo icon. See [BUILD.md](BUILD.md) for optional local name tables.
- The Release build passed with 0 errors and 530 warnings. The offline distribution probe passed. It covered the plugin entry point, the exclusion of maps and mirroring, release resources, local reference fallback, viewport path defaults, and bulk toggle behavior. This exact DLL has yet to undergo in-game acceptance testing on the Chinese client. See [QA.md](QA.md).

## License and provenance

AAA is licensed under GPL-3.0. Third-party components are subject to their respective licenses. See [LICENSE](LICENSE), [LICENSES](LICENSES), [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md), and [THIRD_PARTY_DELTA.md](THIRD_PARTY_DELTA.md).
