import re
from pathlib import Path

new = "6212D0E4786B5FAFAA16881634907DB969EAD7F64513D2D4B2BA635F34D0780A"
doc = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\delivery\AAA_R41_HY_SCENE_ISOLATION.zh-CN.md")
text = doc.read_text(encoding="utf-8")
match = re.search(r"\| AAA\.dll SHA256 \| `([0-9A-F]{64})` \|", text)
print("old hash:", match.group(1) if match else None)
text = re.sub(r"(\| AAA\.dll SHA256 \| `)[0-9A-F]{64}(` \|)", r"\g<1>" + new + r"\g<2>", text)
doc.write_text(text, encoding="utf-8")

packer = Path(r"C:\Users\Administrator\.codex\worktrees\r40-unified\aaa\src\tests\R39InteractionProbe\PackageR41.py")
source = packer.read_text(encoding="utf-8")
source = re.sub(r'DLL_SHA = "[0-9A-F]{64}"', 'DLL_SHA = "' + new + '"', source)
packer.write_text(source, encoding="utf-8")
print("updated")
