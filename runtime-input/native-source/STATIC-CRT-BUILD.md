# R39 角色镜像直连测试包

## 安装与操作

完整解压同一个 ZIP。在已装国服 7.58 与 Dalamud 的 x64 Windows 上，让 Dalamud 加载 `runtime/TimelineRecorder.dll`，保持同目录的 `AaaMirror.Client.dll`、`AaaMirror.Star.dll`、`datachannel.dll` 和其他依赖。玩家无需 SDK、Visual Studio、Codex 或单独启动信令程序。

打开「角色镜像」。任何玩家选中演员后都可点主界面的「创建房间」，默认监听 TCP 42690。把房间码和好友实际能访问的地址分享给好友。对方在主界面填写「房主地址」和房间码后点「加入房间」。地址接受 IPv4、带方括号的 IPv6 或域名，均需附端口。房主可在「连接设置」修改本机监听端口。

连接后，双方进入同一实际加载场景，等对方角色模型就绪，再核对移动、动作和表情。成员撤权、离房、关房及重连仍使用同一个房主权威房间。公共 WSS 未写入本包，自动配对仅在项目配置后才有操作入口。

面板区分本地 IPv4、本地 IPv6 和全球单播 IPv6 候选。候选地址只表示本机配置，不表示外网可达。外地玩家需要能够访问房主 TCP 信令，且双方有可用的 ICE/DTLS UDP 路径。可路由 IPv6 或配置了地址映射的 IPv4 仍要按实际网络验证，单独开放信令 TCP 端口不足以证明成功。

## 加载与分发

- 角色镜像首次开房或入房时，用 Dalamud 提供的 AAA 安装位置解析绝对路径。在 AaaMirror.Star 内部注册 DLL resolver，只从该目录加载 datachannel，其依赖搜索限制为同目录和 Windows System32。记录实际托管程序集路径、加载上下文、组件文件路径、SHA-256、进程架构、原生导出数量及 Win32 错误。
- 文件缺失、架构不匹配、导出错误和无法解析依赖分别提示。成功和失败记录可在普通 Dalamud 日志中看到，无需打开 Debug，也不记录邀请码。未配置公网配对、监听端口冲突、地址不可达和 UDP 超时继续独立显示。
- x64 原生库使用 MSVC `/MT` 重建，二进制导入仅有 `WS2_32.dll`、`bcrypt.dll` 和 `KERNEL32.dll`。分发保留原有第三方许可与对应原生源码归档，没有复制开发机系统目录的 Microsoft DLL。
- 重建采用 A7856BA4 的原生源码归档。按 `R39_NATIVE_SOURCE_20261126.md` 的 Mbed TLS 和 libdatachannel 两次 CMake 配置，各追加 `-DCMAKE_POLICY_DEFAULT_CMP0091=NEW` 和 `-DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded`。AAA 构建以 `-p:MirrorNativeDll=<本次构建输出的 datachannel.dll 绝对路径>` 引用。

## 证据边界

| 验收 | 状态 |
| --- | --- |
| 实载 3C9B55B9 | 旧 UI 报「镜像连接组件不可用」，实际日志仍显示旧 MVID。观察到 FF14 进程持有 TCP 42690 监听，未观察到 datachannel 模块。旧异常类型未捕获。 |
| 本机插件式上下文 | 从流加载 AaaMirror.Star，程序集没有 Location，显式指定安装目录后加载并创建原生 peer。缺文件、坏架构、缺导出分别报告。 |
| 主界面开房和加入 | 离屏 ImGui 实际输入点击，未配置 WSS，验证 IPv4/IPv6、角色数据、双方互换房主、撤权、重连及端口释放。 |
| 国服 7.58 新包实际加载与截图 | **NOT RUN**。当前加载实例未替换。 |
| 另一台普通 Windows 与国服实机互换房主、同图镜像 | **NOT RUN**。 |
| 两个家庭网络之间实际直连 | **NOT RUN**。 |

同一 ZIP 的双机验收先记录两边 DLL 的 MVID 和哈希。A 开房后确认监听和 Dalamud 原生日志，B 进同图观察 A 的角色，A 也观察 B，随后互换角色。各自关闭房间后确认监听撤销。另在不同家庭网络记录连接类型和同步画面。不能用同机模拟替代这些画面。
