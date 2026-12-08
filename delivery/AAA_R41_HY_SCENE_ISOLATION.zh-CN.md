# AAA R41 — HY 场景隔离恢复（国服在线 HY）

基线：`3d48347`（AAA R40 Unified）。
工作分支：`hy/scene-isolation-r41`（`a990430` 保留 FlightAllowedStatus 飞行修复，`d351387` 恢复场景隔离，`1e2e688` 加固与交付记录）。

## 一、根因确认

| 提交 | 变化 |
| --- | --- |
| `ec05b39` | 存在独立模块 `HySceneIsolation.cs`（164 行），HY 用自己的会话接管场景 |
| `f0ba7d3` | ROOM-UNIFIED 删除该文件，HY 判定改为 `LocalGameTransport.IsDetached()` |
| `3d48347` | Unified 合并继承删除，`HasSceneIsolation => LocalGameTransport.IsDetached()` |

因此在线正式服进入 HY 时，`BlockReason`、`CanControlActor`、`HyLocalActorAccess` 全部要求真实断网，
原生跨图根本没有执行到加载阶段。这与 Kawari 世界名判断无关。

## 二、本次修改

### 2.1 恢复 `HySceneIsolation.cs`

按旧模块的职责重建，但会话来源改为 HY 自身：

- `Acquire(position, rotation)`：在任何地图派发前建立会话；
- `OwnsScene`：HY 会话是否有效（钩子启用且仍持有同一连接）；
- `UpdateOrigin` / `Release` / `Dispose`：生命周期与异常退出；
- `CheckAvailability()`：只读预检，供地图面板在进入前显示阻断原因（不执行全模块签名扫描）。

隔离机制（与旧模块一致）：

1. 挂钩区域收包入口（`PacketDispatcher.OnReceivePacket`）与发包入口；
2. 会话期间只放行 keep-alive 与 direct-message 入站包；
3. 出站只放行 zone heartbeat，并把其中的位置/朝向改写成"保留原点"，其余出站包丢弃；
4. 按上游启用两个防火墙伴随钩子：直接消息权限（`checkType == 2` 直接放行）与对象交互屏蔽
   （访问的场景对象没有服务端对应物，交互直接返回 0）；两者都是可选钩子，解析失败只告警不阻断；
5. 返场读回完成后 `Release()`，恢复正常收发。

签名与版本表（与上游 `Memory.cs` 一致）：

| 项目 | 值 |
| --- | --- |
| Send 签名 | `48 89 5C 24 ?? … 48 8B EC 48 83 EC 70` |
| Heartbeat 签名 | `C7 44 24 ?? ?? ?? ?? ?? 48 F7 F1`（disp8 形式需 5 个通配；旧 4 通配形式保留为回退） |
| 直接消息权限签名 | `48 89 5C 24 ?? 57 48 83 EC 20 48 63 FA 41 0F B6 D8` |
| 对象交互签名 | `48 89 5C 24 ?? 48 89 6C 24 ?? 56 48 83 EC 20 48 8B E9 41 0F B6 F0` |
| CN 7.58 (2026.11.03.0000.0000) | heartbeat 872 / keepalive 169 / direct 146 |
| CN 7.59 (2026.11.25.0000.0000) | heartbeat 134 / keepalive 798 / direct 846 |

CN 7.58 的三个 opcode 与上游 `opcodes/2026.11.03.0000.0000.txt` 完全一致（`ZoneUp=872`、`ZoneDown=169,146`）。

### 2.2 `HyWorldRuntime`

- `HasSceneIsolation => isolation is { OwnsScene: true } || LocalGameTransport.IsDetached()`：
  HY 会话优先，离线 QA 仍然可用；在线客户端不再被拒绝；
- `BlockReason` 移除"必须断网"的判定，只保留原生场景就绪与生命周期检查；
- `Enter()` 在派发前用**保留原点**建立会话；会话中途丢失时用原会话锚点重建，绝不用被访问地图的坐标；
- `Advance()` 对会话丢失做 1.5 秒宽限，只有持续丢失才释放并返场；
- `Clear()` / `ReleaseAfterLogout()` / `Dispose()` 补齐释放流程；
- 进入前预检把隔离不可用原因并入 `EntryBlockReason`，面板可见。

### 2.3 `Plugin`

- 创建 `HySceneIsolation` 并传入 `HyWorldRuntime`；
- `LocalGameTransport.IsDetached()` 语义保持原样：原生副本回放、本地房间实体等模块继续按真实断网判断。

### 2.4 飞行

`HyForcedFlight` 保留此前的 `GameControl.Delegates.GetFlightAllowedStatus` 修复
（旧交付包重新解包时确实丢失了该修复，本分支已保留）。

### 2.5 原生场景读取 / HY 会话 / 真实断网三者的拆分
`HyLocalActorAccess` 增加 `CanWriteScene()`，并把 `Read(captureOnly: true)` 的会话检查去掉：

| 判断 | 语义 | 在线时 |
| --- | --- | --- |
| `LocalGameTransport.IsDetached()` | 真实网络脱离（离线 QA、原生副本回放） | false |
| `HySceneIsolation.OwnsScene` | HY 自己的场景会话 | 进入 HY 后 true |
| `HyLocalActorAccess.CanReadScene()` | 原生场景只读就绪（线程、演员、布局、转场） | 可用 |
| `HyLocalActorAccess.CanWriteScene()` | 只读就绪 **且** 有独立场景（HY 会话或真实断网） | 仅 HY 会话内 |

插件调用点按用途切换：

- **写入/改写类**（Ktisis 环境、演员取样生成、房间实体、外观重绘、参数写入、骨骼 IK）→ `CanWriteScene()`；
- **只读类**（原生场景 VFX 捕获、副本场景读取、地图图层读取、活跃场景判定）→ `CanReadScene()`。

这样在线未进入 HY 时也不会去改写在线角色，而 HY 会话内的读写都正常。

### 2.6 UI 调整（本轮按实机反馈）

| 位置 | 调整 |
| --- | --- |
| 天气 / 时间 → 地图区块 | 从面板移除（`DrawLocalMapLayers` 不再绘制，布景隐藏入口一并隐藏） |
| Ktisis 环境编辑器 / Ktisis 工作区 | 去掉"Ktisis 工作区"按钮；"Ktisis 环境编辑器"更名为"环境编辑器" |
| 联机（房间） | "退出房间"移到"复制房间码"之后；房间码输入框默认常显，输入/粘贴后点一次"加入房间"即进入，不再需要先展开再点"加入" |

## 三、验证记录

### 3.1 构建

| 项目 | 结果 |
| --- | --- |
| `dotnet build src/source/TimelineRecorder.csproj -c Release` | PASS（0 error） |
| `build-r40.ps1` 打包 | PASS |
| AAA.dll | 3.0.6.4 |
| AAA.dll SHA256 | `6212D0E4786B5FAFAA16881634907DB969EAD7F64513D2D4B2BA635F34D0780A` |

### 3.2 离线探针（受控数据）

`NativeEye --hy-action-sqpack E:\ffxiv(2000340)\game\CN758-Studio\sqpack`：

```
PASS the local-action transport guard rejects missing and initialized network state.
PASS HY isolation pins the CN 7.58/7.59 opcode profiles and rejects unknown builds.
PASS game-default speed multipliers and finite limits.
PASS double-tap window and camera-relative 3D ghost movement.
PASS shared gaze switches to verified coordinates when a room role is unavailable.
PASS 370 named mount/model links and 10 jump/riding timeline assets from local SqPack.
PASS SDK fixture separates logical/render transforms and checks exact local mount identity and readiness.
PASS editable root and normal mount frames, old QA data and actor root/animation/effects round-trip without a HY marker.
```

`NativeEye --hy-map-sqpack`：PASS（原生布局/副本阶段校验），末行 `Native Scene A/B/revert and on-screen evidence: NOT RUN`。

### 3.3 客户端镜像签名核对

两个国服客户端镜像都做了扫描，四个钩子入口均唯一命中：

| 镜像 | 版本 | send | heartbeat | direct-message | interaction | heartbeat 立即数 |
| --- | --- | --- | --- | --- | --- | --- |
| `E:\ffxiv(2000340)\game\CN758-Studio\ffxiv_dx11.exe` | 2026.11.03 | 1 | 1 | 1 | 1 | `0x368` = 872 ✔ |
| `L:\WeGameApps\rail_apps\ffxiv(2000340)\game\ffxiv_dx11.exe`（当前运行） | 2026.11.25 | 1 | 1 | 1 | 1 | `0x86` = 134 ✔ |

7.59 镜像的完整输出：

```
image ffxiv_dx11.exe 51916032 bytes
send signature hits 1 ['0x1d6f000']
heartbeat signature hits 1 ['0x1cfeb0f']
direct-message signature hits 1 ['0x912980']
interaction signature hits 1 ['0x623250']
heartbeat immediate values ['0x86']
MATCH opcode 0x0086 -> CN 7.59 (134)
MISSING none
```

即两个版本的 heartbeat 立即数分别与各自档案一致；CN 7.58 的三个 opcode 还能与上游
`opcodes/2026.11.03.0000.0000.txt`（`ZoneUp=872`、`ZoneDown=169,146`）对上。

### 3.4 游戏内记录

**第一次（2026-12-07 23:52，CN 7.59）**：加载本构建（DLL MVID `8fddcd39-3ad1-4be7-be95-9afabfdc445b`），
日志记录了两次完整生命周期（132→130、132→174），均安全返场并释放隔离。

**第二次（2026-12-08 11:40–11:45，CN 7.59）**：

```
11:40:43 AAA HY acquired local scene isolation.
11:40:43 AAA HY dispatched native map 1349, starting at GameTerritory = 179
11:40:45 AAA HY read back destination GameTerritory = 1349
11:44:53 AAA HY dispatched native map 1353, starting at GameTerritory = 1349
11:44:55 AAA HY read back destination GameTerritory = 1353
11:45:04 [LocalPlugin] Unloading TimelineRecorder
11:45:05 AAA HY read back restored native map GameTerritory = 179
11:45:05 AAA HY released local scene isolation.
```

| 项目 | 状态 |
| --- | --- |
| 在线（未断网）建立场景隔离 | **PASS**（两次会话） |
| 在线跨图加载 | **PASS**（132→130、132→174、179→1349） |
| 访问中再次切换地图（1349→1353） | **PASS** |
| 目标地图读回确认 | **PASS** |
| 安全返场 | **PASS**（130/174/1349→原地图） |
| **访问中卸载插件**（异常退出路径） | **PASS**：先返场 179 再释放隔离 |
| 插件错误 | 0 条 |
| 客户端崩溃 | 无 |
| 角色控制 / 自由行动 | 用户实机使用中确认可用（可移动、可跳跃） |
| 飞行 / 坐骑停靠 | 待用户逐项确认 |
| 其余 Unified 功能回归 | 未逐项回归 |

核心回归（在线 HY 跨图、连续换图、安全返场、异常卸载清理）已在正式服客户端上验证通过。

## 四、实机验收步骤（受控环境优先）

本机 Dalamud 当前登记的 AAA 开发插件路径为：

```
M:\CODEX\2026-08-13\l-ff14\work\aaa-hy-native-integration\artifacts\AAA-HY-FREE-MOTION-CN759-QA\AAA.dll
```

该目录已整包替换为 R41 构建（原 FREE-MOTION 包已重命名为
`AAA-HY-FREE-MOTION-CN759-QA.bak-20261207`，可随时改回）。因此**不需要改 Dalamud 路径**：
在 `/xlplugins` 里重新启用 TimelineRecorder 即加载 R41。

若要使用独立目录，也可把 DevPlugin 路径指向
`...\artifacts\AAA-R41-HY-ISO-CN759-QA\AAA.dll`。

该 DLL 同时支持 2026.11.03 / 2026.11.25 两个客户端版本档案（两个镜像均已离线核对）。

1. 在 CN758-Studio 安装本次 `AAA.dll`，重启客户端；
2. 打开 HY 面板，确认无"缺少已核对的场景接管配置"等阻断提示；
3. 进入任意普通地图（同一大区），观察是否加载成功、角色是否可控制；
4. 测试自由行动、双击空格起飞、坐骑召唤与停靠；
5. 点击返场，确认回到原点、坐标/朝向/天气/BGM 恢复；
6. 异常路径：加载中点击返场、加载中切换地图、加载中断线/切换角色，确认不残留钩子（重启后网络正常）。

日志关键字：`AAA HY acquired local scene isolation`、`AAA HY released local scene isolation`、
`AAA HY scene isolation was lost`。

## 五、修改文件清单

- `src/source/TimelineRecorder.Game.Hyperborea/HySceneIsolation.cs`（新增）
- `src/source/TimelineRecorder.Game.Hyperborea/HyWorldRuntime.cs`
- `src/source/TimelineRecorder.Game.Hyperborea/HyLocalActorAccess.cs`（读写判断拆分）
- `src/source/TimelineRecorder/Plugin.cs`
- `src/source/TimelineRecorder.Game.Hyperborea/HyForcedFlight.cs`（保留飞行修复）
- `src/source/TimelineRecorder.Ui/DirectorPropertiesPanel.Environment.cs`（UI 名称与按钮）
- `src/source/TimelineRecorder.Ui/DirectorPropertiesPanel.ActorMirror.cs`（房间加入/退出布局）
- `src/source/TimelineRecorder.Ui/DirectorPropertiesPanel.World.cs`（隐藏地图区块）
- `src/tests/R39InteractionProbe/HyActionProbe.cs`（新增隔离档案断言）
- `src/tests/R39InteractionProbe/HySignatureScan.py`（镜像签名核对工具）
- `src/tests/R39InteractionProbe/PackageR41.py`（交付打包脚本）
- `src/tests/R39InteractionProbe/SplitSceneAccess.py`（调用点读写拆分脚本）

## 六、风险说明

- 会话期间出站仅放行 heartbeat、入站仅放行 keep-alive/direct，聊天与组队包会被丢弃，属预期行为；
- 若官方客户端更新导致签名或 opcode 变化，`CheckAvailability()` 会明确报错并拒绝进入，不会带着错误配置接管；
- CN 7.59 的 opcode 档案来自既有版本表，本轮没有 7.59 可执行镜像可用于离线核对；
- 在线状态下的只读路径（原生场景 VFX 捕获、副本场景读取、地图图层读取）现在可用，它们只读取原生数据，不做写入；
- `ZoneClientPingPacket` 的字段偏移（位置 0x2C / 朝向 0x38）沿用旧模块，无法离线核对。
