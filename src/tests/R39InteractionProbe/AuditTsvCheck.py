import csv
from collections import Counter

path = r"D:\CODEX\2026-08-13\l-ff14\work\aaa-r40-world-groups-expanded\AAA-R40-WORLD-MAP-AUDIT.tsv"
with open(path, encoding="utf-8-sig", newline="") as handle:
    rows = list(csv.DictReader(handle, delimiter="\t"))

print("maps:", len(rows))
crossed = [row for row in rows if int(row["新增跨图层组合"]) > 0]
print("maps with new cross-layer assemblies:", len(crossed))
print("total new cross-layer assemblies:", sum(int(row["新增跨图层组合"]) for row in crossed))
print("unread references total:", sum(int(row["未读到的引用"]) for row in rows))
print("generic-only shared groups total:", sum(int(row["原生共享组仅有通用名称"]) for row in rows))
for row in crossed:
    print(" ", row["地图"], row["代码"], row["新增跨图层组合"])
