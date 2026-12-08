import hashlib
import json
import shutil
import zipfile
from pathlib import Path

PKG = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\validation\r3-package")
OUT = Path(r"D:\CODEX\2026-08-13\l-ff14\work\aaa-r3-cn758")
OUT.mkdir(parents=True, exist_ok=True)

dll = PKG / "AAA.dll"
dll_sha = hashlib.sha256(dll.read_bytes()).hexdigest().upper()
files = sorted(p for p in PKG.rglob("*") if p.is_file())
zip_path = OUT / "AAA-R3-CN758-QA.zip"
if zip_path.exists():
    zip_path.unlink()
with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as archive:
    for path in files:
        archive.write(path, path.relative_to(PKG).as_posix())

qa = {
    "product": "AAA R40 Unified + Evercold R3 registration",
    "edition": "CN758",
    "dllSha256": dll_sha,
    "fileCount": len(files),
    "registry": {"hair": 54, "equipment": 255, "animations": 60, "moves": 12,
                 "skills": 49, "vfx": 106, "monsters": 20},
    "checks": {
        "evercoldRegistry": "PASS",
        "airshipAssemblies": "PASS",
        "worldModelAssemblies": "PASS",
        "hyAction": "PASS",
    },
    "clientRows": {"missingSkills": 49, "missingMonsters": 4,
                   "note": "R3 payload not installed in the running CN 7.59 client; 16 of 20 monster models already exist natively."},
    "inGame": "NOT RUN",
}
(OUT / "QA.json").write_text(json.dumps(qa, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

md = f"""# AAA Evercold R3 · CN758 完整测试包

- DLL SHA256：`{dll_sha}`
- 文件数：{len(files)}
- 基于：AAA R40 Unified 当前完整版本（含 HY 场景隔离、自由飞行、环境编辑器、物体组合、联机、收藏夹）

## 已合入的 R3 资源登记

| 项目 | 数量 | 状态 |
| --- | --- | --- |
| 发型体型记录 | 54 | PASS |
| 服装登记 | 255（38 个模型组，含 LocalItemId/Name） | PASS |
| 原生动画登记 | 60（另 12 条移动动作） | PASS |
| 技能 ID | 49 | 已登记；客户端 Action 行由 R3 资源包提供 |
| VFX 资源 | 106 | PASS |
| 怪物外观目录 | 20 | 已登记；16 个模型在当前客户端已存在，4 个随 R3 资源包提供 |

## 验证

- `--evercold-catalog`：PASS（54/255/106/49/20）
- `--airship-assemblies`：5 项 PASS
- `--world-model-assemblies`：58 项 PASS
- `--hy-action-sqpack`：8 项 PASS
- 游戏内加载与外观/动画实测：**NOT RUN**

## 说明

- 沿用原生 ID 与现有外观/动画调用机制；未新增独立资源通道。
- 未使用旧私服分支编译的 DLL；本包由当前完整源码重新构建。
- 技能与怪物在客户端缺少对应表行时会被自动跳过，不会报错。
"""
(OUT / "QA.md").write_text(md, encoding="utf-8")

lines = []
for path in [zip_path, OUT / "QA.json", OUT / "QA.md"]:
    lines.append(f"{hashlib.sha256(path.read_bytes()).hexdigest().upper()}  {path.name}")
(OUT / "SHA256SUMS.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")
print(dll_sha[:16], len(files))
print("\n".join(lines))
