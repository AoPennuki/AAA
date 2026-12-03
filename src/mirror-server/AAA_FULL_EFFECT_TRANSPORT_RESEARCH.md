# AAA 全量效果收发研究

2026-11-24 · 实验分支 `experiment/actor-mirror` · 源码审计及离线样本测量

**AAA 的可编辑效果可以逐项接入同一个中继。** 完整同步需要覆盖三种用户操作。看见对方现在的效果，需要实时状态和动作事件。拿到对方的动画并继续编辑，需要工程快照和编辑增量。听到对方导入的参考音频或使用同一自定义素材，则需要双方绑定同一素材或另行授权传送素材。前两种已有较多本地读写入口，跨骨架、地图、客户端版本的实际显示仍需单独验证。

## 已有能力和具体缺口

| 用户在 AAA 里改动的内容 | 源码事实 | 接收端如何还原 |
| --- | --- | --- |
| 角色位置、朝向、显隐、湿度、透明度、身体和主副手缩放、武器显隐 | v2 已接入。接收端只应用到经过归属和就绪校验的虚拟单位。参数暂时读不到时当前代码保留上次应用的值。 [角色镜像控制器](../source/TimelineRecorder.Recording/TimelineController.ActorMirror.cs#L112) · [效果读写](../source/TimelineRecorder.Recording/TimelineController.ActorMirror.Effects.cs#L18) | 保留最新状态覆盖模式。新增明确的“清除此通道”操作，使撤销覆盖和暂时读不到具有不同结果。 |
| 动作、速度、嘴型、播放进度 | v2 发送 14 槽的动作 ID 和速度。已有调度器时间读取、单次播放和有限条件下的动作定位。单次动作和同 ID 连续重触发仍有缺口。 [动画驱动](../source/TimelineRecorder.Game/ActorAnimationDriver.cs#L82) · [定位与相位](../source/TimelineRecorder.Game/ActorAnimationDriver.PlaybackControls.cs#L127) | 发动作实例编号、槽、ID、开始时间、速度和清除事件。首次收到当前持续动作时定位到可支持的相位。短动作通过事件传输，保留顺序，重连后跳过已结束的瞬时事件。 |
| 模型、种族脸型、发型、装备、武器、饰品、染色、着色和替换变体 | `ActorAppearanceArchive` 保存角色外观、运行参数、部分着色配置和 `DataPath`。工程快照读取的是编辑者保存的基础外观，实时镜像还要读正在生效的外观。 [外观档案](../source/TimelineRecorder.Timeline/ActorAppearanceArchive.cs#L9) · [保存及导入映射](../source/TimelineRecorder.Recording/TimelineController.AppearanceArchive.cs#L9) · [外观驱动](../source/TimelineRecorder.Game/BrioActorAppearanceDriver.cs#L46) | 配对先发外观基线，修改后发新版本。接收端查本地游戏表、验证模型及装备字段，应用到镜像单位。记录模型代次，重绘就绪后重新应用与新模型兼容的参数、动作和姿态。 |
| 注视、眼皮开度、脸部、手部、身体、装备与饰品骨骼、IK/FK | 注视目标含原生对象 ID；眼开度驱动有绑定与模式范围。骨骼身份已有名称、局部骨架、槽位。已计算姿态接口会核对角色、时间和骨架；未提交的 IK/骨骼草稿另存在控制器。 [注视轨](../source/TimelineRecorder.Timeline/ActorGazeKeyframe.cs#L19) · [眼开度驱动](../source/TimelineRecorder.Game/NativeEyeDriver.cs#L35) · [骨骼标识](../source/TimelineRecorder.Timeline/ActorBoneTrack.cs#L12) · [姿态采样](../source/TimelineRecorder.Game/BrioActorBoneDriver.cs#L225) · [骨骼草稿](../source/TimelineRecorder.Recording/TimelineController.ActorBones.cs#L74) | 同步作用到镜像的已计算姿态。初次提交骨架描述，后续发送有变化的骨骼分量。相同骨架直接映射，异骨架尝试已有重定向。注视用配对角色、共享物件或同布局坐标映射。若接收者要继续编辑 IK，再单独同步约束、锚点和通道。 |
| 角色特效、场景特效、道具、家具、模型、点光与聚光 | 场景条目已有资源标识、变换、颜色、光参数、速度、显隐、关键帧和开始/停止 Cue，施放者与目标可按演员槽重绑。已有物件读写及演员 VFX 挂载和释放入口。 [物件模型](../source/TimelineRecorder.Timeline/SceneObjectTimeline.cs#L9) · [场景驱动](../source/TimelineRecorder.Game/BrioSceneObjectDriver.cs#L119) · [演员 VFX](../source/TimelineRecorder.Game/OwnedActorVfxDriver.cs#L25) | 物件通过稳定 ID 增改删，VFX 用有序事件。持续特效进入当前状态，瞬时特效记录有效期。资源缺失或场景布局不同的终端先保留逻辑记录，条件满足才生成本地实例。 |
| 镜头及导演、天气和时间 | 工程含相机位置、镜头、视野、距离、景深、跟随槽位、天气序列、游戏时间、速度、循环和导演设置。 [相机轨](../source/TimelineRecorder.Timeline/CameraTimeline.cs#L7) · [相机跟随](../source/TimelineRecorder.Timeline/SceneCameraActorLink.cs#L3) · [世界轨](../source/TimelineRecorder.Timeline/WorldTimeline.cs#L10) · [导演设置](../source/TimelineRecorder.Timeline/SceneDirectorSettings.cs#L3) | 作为场景共享。接收者选择预览或使用共享镜头，保存和编辑能力独立于当前是否正在观看。跟随对象从共享 ID 对应本地单位。天气与时间写本地 AAA 显示。 |
| 整套角色/场景工作区和参考音频 | `.gaactor` 包含演员槽与注视目标，`.gaaa` 包含演员、物件、世界、相机、关键帧组、导演、音频引用。音频引用保存本机路径、起点、音量。 [角色工程](../source/TimelineRecorder.Timeline/ActorProjectFile.cs#L7) · [场景工程](../source/TimelineRecorder.Timeline/SceneProjectFile.cs#L27) · [音频引用](../source/TimelineRecorder.Timeline/SceneAudioReference.cs#L7) | 工程字段按共享身份导出和校验。音频的起点、音量可直接同步，文件本身由双方选择本地匹配或明确上传，远端消息只引用素材 ID。 |

## 一条连接上的四种数据

| 消息类 | 谁持有当前值 | 通道行为 |
| --- | --- | --- |
| `ACTOR_STATE` | 每个发布角色的最新状态 | Root、显隐、参数、可插值姿态。按角色序号去旧，积压时合并。 |
| `EFFECT_STATE` / `EFFECT_EVENT` | 发布者提交外观版本、持续效果状态和动作事件 | 外观、骨架描述与动作事件有版本或独立事件号。接收端先应用外观及就绪代次，再消费对应姿态。连续动作不会被 Root 覆盖。 |
| `PROJECT_SNAPSHOT` / `PROJECT_OP` | 共享工作区存档及有序操作流 | 入房取一次快照，随后同步轨道、物件、组及关键帧编辑。操作含唯一 ID、实体 ID、预期版本、房间序号。重连可续读，遇缺口重取基线。撤销作为一条有版本的编辑，删除留记录阻止迟到修改复活对象。 |
| `ASSET_REF` | 双端各自的资源目录，或另行上传的文件 | 通过游戏资源键或素材哈希比对。传输大小受限、可校验的素材块可使用独立下载口。 |

初次加入先取得角色/工程快照及版本，再应用高于快照水位的操作。角色状态只推给获授权的接收端。需要协作编辑时，按角色轨道或对象分配编辑权，或者以预期版本拒绝冲突。服务端存储可验证的逻辑数据，客户端现有驱动负责渲染。协议须使用不同的消息类型区分“没有新读数”“修改成零或隐藏”“撤销覆盖”。

## 为什么需要扩展 v2

- **4,096 字节上限已经覆盖不了完整工程。** 对当前 Git 跟踪的五个 `.gaaa` / `.gaactor` 样本实测，原始字节分别在 **3,149–13,756 B**，gzip level 6 后为 **706–1,605 B**。五个样本都是小型回归工程，测量只说明现有帧大小不足。压缩后的大型骨骼项目仍需有界分块及完整性校验。 [v2 接收上限](../source/TimelineRecorder.Mirror/MirrorProtocol.cs#L66)
- **最新帧队列只适合实时状态。** 当前发布和中继各用容量 1 的 `DropOldest`。把“删椅子”“插关键帧”或瞬时动作开始塞进这个队列，会被下一帧覆盖。应加有序队列、确认、恢复游标和接收端幂等应用。 [发布队列](../source/TimelineRecorder.Mirror/MirrorLink.cs#L18) · [订阅队列](Program.cs#L155)
- **本地导入和网络应用的身份规则不同。** `ImportActorProject` 和 `ImportSceneObjects` 会重新生成部分 ID，整场景导入还依赖本地演员顺序。可以复用工程模型和规范化校验，网络应用仍要保留共享 ID 并建立本地映射，才能在第二次编辑时找到前一次创建的对象。远端数据不得直接照用本机地址、对象槽、演员序号或原生对象 ID。 [角色导入](../source/TimelineRecorder.Recording/TimelineController.ActorProject.cs#L58) · [物件导入](../source/TimelineRecorder.Recording/TimelineController.SceneObjects.cs#L373) · [场景导入](../source/TimelineRecorder.Recording/TimelineController.cs#L5714)
- **骨骼和布局决定实际效果。** 骨骼关键帧已有源静止姿态和目标重定向路径。实时姿态要经过本地驱动已满足的模式条件。地图字符串替换后，客户端实际布局可以与逻辑区域 ID 不同。共享记录有充分信息时仍可接收，具体显示待本地骨架或布局匹配。 [骨骼关键帧](../source/TimelineRecorder.Timeline/ActorBoneTrack.cs#L47) · [地图布局研究](../MAP_STAGE_SWITCHING_DESIGN_BACKLOG_20261123.md#L23)

举例按每个骨骼变换约 44 B 计算，包含索引、位置、旋转、缩放，200 根骨骼每秒 15 次全量传输约 **132 kB/s 每角色**。八个接收端则约 **1.06 MB/s 服务端下行每角色**，尚未算其他通道和传输开销。首包发全量，后续做变化检测和短期合并，实际大小需用真实姿态样本测。

## 继续实现的验收顺序

1. **外观完整基线与改变通知。** 同一配对码下，接收端第一次就看到已有外观。发布者换装、换染色或切模型，接收端模型更新后恢复最近的位置、动作和特殊参数。测试换装时重连、资源不存在与更新撤销。
2. **生效姿态与动作语义。** 同一次测试涵盖两次相同动作、开始和停播、头眼注视、手指、脸部、身体和装备骨骼。先测相同角色骨架，再测异骨架。将骨骼、注视和 VFX 接进现有可控驱动。
3. **工程和场景收发。** 两台 AAA 互传一份含演员、家具、灯光、镜头和世界轨的工程。B 可在本地打开并编辑。A 移动同一家具时 B 更新已有条目，A 删除后 B 不产生副本，B 重连仍保持删除。按共享权限再开启反向编辑和视角跟随。
4. **资产和版本。** 用音频引用、缺失外观、跨版本资源和字符串换图分别验证“记录已收到，局部暂未应用”的反馈。角色镜像、场景编辑和文件数据分别测大小、延迟及慢连接恢复。

本次完成源码研究和五份现有工程的离线大小测量。协议扩展、全量收发和游戏内表现属于后续实现与实机验收。
