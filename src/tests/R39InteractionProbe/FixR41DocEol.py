"""Reapply the final delivery edits on LF line endings, avoiding whole-file churn."""
from __future__ import annotations

import subprocess
from pathlib import Path

REPO = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa")
DOC = "delivery/AAA_R41_HY_SCENE_ISOLATION.zh-CN.md"
PACKER = "src/tests/R39InteractionProbe/PackageR41.py"
NEW_HASH = "6212D0E4786B5FAFAA16881634907DB969EAD7F64513D2D4B2BA635F34D0780A"

SECTION = """### 3.4 游戏内记录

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

"""

subprocess.run(["git", "reset", "--soft", "HEAD~1"], cwd=REPO, check=True)
subprocess.run(["git", "checkout", "HEAD", "--", DOC, PACKER], cwd=REPO, check=True)

doc = REPO / DOC
text = doc.read_bytes()
start = text.index("### 3.4".encode())
end = text.index("## 四、".encode())
text = text[:start] + SECTION.encode() + text[end:]

old_hash = b"4C8CF598E86757CC26DFC54311DCCF740EE2724FB14589E735900B091C103920"
if old_hash in text:
    text = text.replace(old_hash, NEW_HASH.encode())
doc.write_bytes(text)

packer = REPO / PACKER
source = packer.read_bytes()
source = source.replace(old_hash, NEW_HASH.encode())
packer.write_bytes(source)
print("reapplied on LF, bytes:", len(text), len(source))
