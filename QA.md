# AAA 3.0.5.0 R39 public preview verification

The public distribution was built from the tagged source archive, derived from the frozen baseline `da510873aec71c85a3dd8b645991b7695150e0ce` with resource redistribution changes. The SHA-256 of the public `AAA.dll` is `ED4B556CADA6673B9A22E5D284D1324A57F18BD585576CBE884C8EBA991CE276`.

| Check | Result |
| --- | --- |
| Release build with .NET SDK 10.0.402 and the CN Dalamud Hooks 15.0.4.0 SDK | PASS, 0 errors and 530 warnings |
| Offline distribution probe | PASS, plugin identity and entry point, retained director entry points, map and mirror exclusion, resource exclusions, local reference fallbacks, viewport path defaults and bulk toggles |
| VFX creation gate | Verified by source inspection, VFX creation and editing remain gated, existing project VFX data is retained |
| In-game acceptance on the Chinese 7.58 client | NOT RUN |

国服 7.58 / Dalamud API 15。Release 编译成功，0 错误、530 条警告。冻结发行包离线探针已通过。实际游戏内验收尚未执行。
