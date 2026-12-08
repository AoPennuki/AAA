# AAA R40 Unified 剔除项检查

| 项目 | 结果 |
| --- | --- |
| `HySceneIsolation.cs` | 仍为删除。三方合并时拒绝了 VERSION-PARITY 的修改。 |
| Windows TCP 表扫描、回环地址白名单 | AAA 产品源码中无 `GetExtendedTcpTable`、`HasIsolatedTestConnection` 或基于回环地址的 HY 准入。 |
| 游戏封包接管及心跳改写 | 插件启动、普通区域接入、地图阶段加载、Ktisis、原生回放均未重接旧钩子。HMapSync 原版归档随许可证保留，集成阶段入口使用场景加载钩子。 |
| 独立副本观战 | 保持合并至普通房主区域。产品运行时无旧 `RoomDutyView`、`dutySpectator`、`dutySpectating` 或旧操作按钮。 |
| 实际隔离 | HY、原生阶段写入与本地增量回放读取实际的游戏传输脱离状态。官方在线跨区域加载未启用。 |
| 旧调试环境配置 | 公网配置由已校验的包内 WSS 资源提供。测试中继由测试构造或显式独立构建指定。 |
| 原生对象生命周期及房间权限 | 保留既有角色、布局、归属和权限验证。跨 SDK 测试复用了原有房间协议。 |
