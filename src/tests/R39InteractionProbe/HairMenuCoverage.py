import json
from pathlib import Path

path = Path(r"E:\ffxiv(2000340)\game\CN758-Studio\Evercold-Character-HairMenu-R5\native-asset-readback.json")
data = json.loads(path.read_text(encoding="utf-8-sig"))

races = {1: "人族", 2: "精灵族", 3: "拉拉菲尔族", 4: "猫魅族", 5: "鲁加族", 6: "敖龙族", 7: "硌狮族", 8: "维埃拉族"}
tribes = {
    1: "中原之民", 2: "高地之民", 3: "森林之民", 4: "黑影之民",
    5: "平原之民", 6: "沙漠之民", 7: "逐日之民", 8: "护月之民",
    9: "北洋之民", 10: "红焰之民", 11: "晨曦之民", 12: "暮晖之民",
    13: "赫利昂族", 14: "失落之民", 15: "拉瓦族", 16: "维娜族",
}
genders = {0: "男", 1: "女"}

rows = sorted(data["menuRows"].items(), key=lambda kv: int(kv[0]))
print(f"{'行':>3} {'种族':<12} {'部族':<10} {'性别':<3} {'已挂发型':<14} 无空位")
for key, row in rows:
    linked = ",".join(sorted(row.get("linked", {}), key=int)) or "-"
    no_slot = ",".join(str(x) for x in row.get("noFreeSlot", [])) or "-"
    print(f"{key:>3} {races.get(row['race'], row['race']):<12} {tribes.get(row['tribe'], row['tribe']):<10} "
          f"{genders.get(row['gender'], row['gender']):<3} {linked:<14} {no_slot}")

print("\n合计行数:", len(rows))
full = sum(1 for _, r in rows if len(r.get("linked", {})) == 3)
partial = [(k, r) for k, r in rows if len(r.get("linked", {})) < 3]
print("三款齐全的部族:", full, " 不齐的:", len(partial))
for key, row in partial:
    print("  不齐:", key, races.get(row['race']), tribes.get(row['tribe']), genders.get(row['gender']),
          "linked=", row.get("linked"), "noFreeSlot=", row.get("noFreeSlot"))

lalafell = [(k, r) for k, r in rows if races.get(r["race"]) == "拉拉菲尔族"]
print("\n拉拉菲尔族明细:")
for key, row in lalafell:
    print(" ", key, tribes.get(row["tribe"]), genders.get(row["gender"]), "linked=", row.get("linked"))
