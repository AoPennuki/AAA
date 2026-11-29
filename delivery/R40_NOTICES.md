# AAA R40 对应源码

本客户端配套的源码包与运行包使用相同的版本前缀，文件名以 `-SOURCE.zip` 结尾。源码包包含 AAA 源码、HMapSync 原件和国服适配、镜像客户端与服务端源码、构建脚本和原生库源码。`HMapSync_FULL_PORT_CN758/HMAPSYNC_FULL_SOURCE_PARITY.csv` 按上游文件列出原件与适配件的校验值。公开包隐藏地图工具入口并停用原生场景切换。HMapSync 上游提交为 `f62459344c41597ffbf7a7abc8124e595ad4bc84`。[HMapSync 上游](https://github.com/Enceladeum/HMapSync/tree/f62459344c41597ffbf7a7abc8124e595ad4bc84)

HMapSync 采用 GNU Affero General Public License v3。上游版权和许可声明保存在源码原件与运行包的 `LICENSES` 目录中。MessagePack 2.5.302 和 Microsoft.NET.StringTools 17.6.3 的许可原文也在同一目录。房间客户端可选使用的原生 `datachannel.dll` 对应源码、编译选项和依赖版本在源码包的 `runtime-input/native-source`。
