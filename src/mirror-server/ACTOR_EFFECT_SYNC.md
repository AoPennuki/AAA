# AAA 效果同步清单

角色镜像实验分支 · 协议 v2

## 已接入角色实时镜像

接收端通过配对码得到源角色的最新状态。只有匹配区域且属于 AAA 的本地虚拟单位能应用数据。参数变化时才写入已有驱动。断线、停止或切场景会释放镜像应用的状态。单个参数暂时无法读取时，保留该通道的上次显示，等下个可用样本。

| 通道 | 现有读写入口 | v2 传输内容 |
| --- | --- | --- |
| 位置、朝向 | [ActorRootDriver](../source/TimelineRecorder.Game/ActorRootDriver.cs) 的 TryRead 和 TryApply | XYZ、偏航、可选四元数 |
| 动画 | [ActorAnimationDriver](../source/TimelineRecorder.Game/ActorAnimationDriver.cs) 的 TryReadAll、TryApply、TryApplyTimelineSpeed | 14 槽的动作 ID 和速度 |
| 角色显隐 | [演员列表](../source/TimelineRecorder.Recording/TimelineController.ActorList.cs) 的角色与组显隐及 [Brio 显隐驱动](../source/TimelineRecorder.Game/BrioActorAppearanceDriver.Visibility.cs) | 角色加所在组的最终显隐 |
| 特殊参数 | [ActorParameterDriver](../source/TimelineRecorder.Game/ActorParameterDriver.cs) 的 TryRead、TryApply、Reset | 三路湿度、透明度、身体缩放、主手和副手 XYZ 缩放 |
| 武器显隐 | [Brio 武器显隐驱动](../source/TimelineRecorder.Game/BrioActorAppearanceDriver.Weapons.cs) 的 TryReadWeaponVisibility 和 TryApplyCopiedWeaponVisibility | 主手、副手、道具手、整体武器四个开关 |

## 接入其余可编辑项

| 类别 | 已找到的入口 | 同步方式和关键验收 |
| --- | --- | --- |
| 外观、模型和装备 | [Brio 外观驱动](../source/TimelineRecorder.Game/BrioActorAppearanceDriver.cs) 的 TryRead、TryApply；[ActorAppearanceArchive](../source/TimelineRecorder.Timeline/ActorAppearanceArchive.cs) 的字段映射 | 在配对和换装时发外观快照。角色模型、种族、体型配置、装备、武器、染色及饰品各自校验本地表。重绘完成后重放最新位置、动作及特殊参数。接收方缺资源时继续使用当前可显示模型。 |
| 着色与身体变体 | [IActorAppearanceDriver](../source/TimelineRecorder.Game/IActorAppearanceDriver.cs) 的 TryReadShaders、TryApplyShaders、TryReadDataPath、TryApplyDataPath | 发送已有参数映射和经验证的枚举字段。重新换装、撤销覆盖与退出配对时验收还原。 |
| 注视、眼睛、嘴型和表情 | [注视驱动](../source/TimelineRecorder.Game/GposeActorGazeDriver.cs) 的 TryRead、TryApplyLive；[眼开度驱动](../source/TimelineRecorder.Game/NativeEyeDriver.cs)；[演员动画轨](../source/TimelineRecorder.Timeline/ActorAnimationTimeline.cs) | 注视对象用配对角色身份重映射到本地，坐标目标需验证布局。读取眼开度时验证对应角色和场景模式。支持嘴型和表情的动作开始、停止、重复触发。 |
| 骨骼、脸部骨骼、IK/FK 和附属骨骼 | [Brio 骨骼驱动](../source/TimelineRecorder.Game/BrioActorBoneDriver.cs) 的 ListBones、TryRead、Publish；[ActorBoneTrack](../source/TimelineRecorder.Timeline/ActorBoneTrack.cs) | 优先同步识别到的最终姿态，使用稳定骨骼标识、骨架版本和有界批量更新。专门验证脸部、手指、武器、服饰和异骨架映射。作者的 IK 锚点、约束和轨道作为独立的工程编辑数据。 |
| 道具挂载、特效和动作事件 | [OwnedActorVfxDriver](../source/TimelineRecorder.Game/OwnedActorVfxDriver.cs) 的 TryPlay、ReleaseBinding；[演员动画轨](../source/TimelineRecorder.Timeline/ActorAnimationTimeline.cs) | 在发起处编号，发送开始、结束、资源标识和目标。迟到或重连时恢复持续效果，已过期的一次性效果无需补演。 |
| 角色时间轴及工程编辑 | [SceneActorSlot](../source/TimelineRecorder.Timeline/SceneActorSlot.cs)、[ActorAnimationTimeline](../source/TimelineRecorder.Timeline/ActorAnimationTimeline.cs) | Root、动作、嘴型、注视、眼、参数、种族、骨骼轨、已烘焙片段和 VFX 首次用工程快照，之后按稳定 ID 发送带顺序的编辑增量。含时间、插值、停用轨、循环、组、撤销、删除的变动均需保留。 |
| 场景及导演数据 | [SceneProjectFile](../source/TimelineRecorder.Timeline/SceneProjectFile.cs)、[场景物件管理](../source/TimelineRecorder.Recording/TimelineController.SceneObjects.cs) | 物件、灯光、场景 VFX、天气和时间、相机、焦点连接、音频引用、关键帧组及导演设置按场景授权。对方选择是否接管本地视角。物件用共享稳定 ID 和实际布局标识，地图加载变化时保留逻辑状态。 |

实时状态可覆盖旧帧，外观快照、场景编辑和动画事件需要各自的版本或顺序。接收端把数据映射到现有 AAA 实体与驱动，并跟踪同步来源，避免应用完又回传。同一人可读取的范围由角色配对和场景授权决定。工程导入使用现有解析及校验入口，按协议传可移植字段，资源与绑定在接收端本地解析。

双机验收先确认一端连续切换显隐、武器状态和五路参数时，另一端虚拟单位对应变化，停用后能恢复。随后分别验证换装重绘、同 ID 动作重触发及多骨架兼容。每个通道需覆盖新接收端拿基线、修改后收到变化、撤销后恢复和局部失效的表现。
