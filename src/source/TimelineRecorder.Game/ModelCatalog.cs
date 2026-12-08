// Catalogue adapter: original Brio FromBNpc/FromENpc/FromNpcEquip mappings;
// user workbook supplies name links only. Native 7.58 sheets own all model/gear values.
using System;
using System.Collections.Generic;
using System.Linq;
using Brio.Game.Actor.Appearance;
using Brio.Resources;
using Lumina.Excel.Sheets;
namespace TimelineRecorder.Game;
public sealed record ModelCatalogEntry(int ModelId,string Name,string Category,uint SourceId,uint EquipId,string ModelCode,string Aliases,ActorAppearance? Preset,uint Icon=0,string SourceIds="",int SourceCount=1,string WeaponNames="")
{
    public string MainHand=>Preset is { } a?Weapon(a.Weapons.MainHand):"—";
    public string OffHand=>Preset is { } a?Weapon(a.Weapons.OffHand):"—";
    private static string Weapon(FFXIVClientStructs.FFXIV.Client.Game.Character.WeaponModelId id)=>id.Id==0?"无 / None":$"{id.Id},{id.Type},{id.Variant} · D{id.Stain0}/{id.Stain1}";
    public string SearchText=>$"{Name} {ModelId} {Category} {SourceId} {EquipId} {ModelCode} {Aliases} {MainHand} {OffHand} {SourceIds} {WeaponNames}";
}
public sealed class ModelCatalog
{
    public List<ModelCatalogEntry> Entries {get;}=new();
    public List<string> Issues {get;}=new();
    private sealed class Reference {public List<ModelHint> Models{get;set;}=new();public List<NpcHint> BattleNpcs{get;set;}=new();}
    private sealed class ModelHint {public int ModelId{get;set;}public int Model{get;set;}public int Base{get;set;}public int Variant{get;set;}public string Code{get;set;}="";public string Aliases{get;set;}="";}
    private sealed class NpcHint {public uint BaseId{get;set;}public uint[] NameIds{get;set;}=Array.Empty<uint>();public string ReferenceName{get;set;}="";public int ModelId{get;set;}public uint EquipId{get;set;}}
    public static ModelCatalog Build(GameDataProvider data)
    {
        var result=new ModelCatalog();
        var reference = LocalReferenceData.Read<Reference>("ModelNameHints.json") ?? new Reference();
        var hints = (reference.Models ?? []).OfType<ModelHint>().GroupBy(x=>x.ModelId).ToDictionary(x=>x.Key,x=>x.First());
        var npcs = (reference.BattleNpcs ?? []).OfType<NpcHint>().GroupBy(x=>x.BaseId).ToDictionary(x=>x.Key,x=>x.ToArray());
        var names=data.GetExcelSheet<BNpcName>();var models=data.GetExcelSheet<ModelChara>();
        var npcNames=new ResourceProvider().GetResourceDocument<Dictionary<string,string>>("Data.NpcNames.json");
        string Fallback(string key)
        {
            if(!npcNames.TryGetValue(key,out var value))return "";
            if(value.StartsWith("N:")&&uint.TryParse(value.AsSpan(2),out uint nameId))return names.TryGetRow(nameId,out var nativeName)?nativeName.Singular.ToString():"";
            return value;
        }
        (string,string) Metadata(int modelId)
        {
            if(!models.TryGetRow((uint)modelId,out var row))return ("","");
            string code=row.Type switch {3=>$"m{row.Model:0000}b{row.Base:0000}",2=>$"d{row.Model:0000}e{row.Base:0000}",_=>modelId==0?"人形拼装 / Human Customize":$"c{row.Model:0000}b{row.Base:0000}"};
            string aliases="";
            if(hints.TryGetValue(modelId,out var hint)&&hint.Model==row.Model&&hint.Base==row.Base&&hint.Variant==row.Variant&&((hint.Code?.StartsWith("m")==true&&row.Type==3)||(hint.Code?.StartsWith("d")==true&&row.Type==2)||(hint.ModelId==0&&row.Type==1)))aliases=hint.Aliases??"";
            return (code,aliases);
        }
        bool Valid(int id)=>id==0||models.TryGetRow((uint)id,out var row)&&row.Type is >=1 and <=3&&row.Model!=0;
        void Add(int id,string name,string category,uint source,uint equip,ActorAppearance? preset,uint icon=0,string alias="")
        {
            if(!Valid(id))return;
            if(string.IsNullOrWhiteSpace(name))name=$"未收录名称 / {category} {source}";
            var meta=Metadata(id);
            string weaponNames="";
            if(preset is {} actual)
            {
                var main=data.ModelDatabase.GetModelById(actual.Weapons.MainHand,ActorEquipSlot.MainHand);
                var off=data.ModelDatabase.GetModelById(actual.Weapons.OffHand,ActorEquipSlot.OffHand);
                weaponNames=$"{main?.Name} {off?.Name}".Trim();
            }
            result.Entries.Add(new(id,name,category,source,equip,meta.Item1,preset.HasValue?alias:alias+" "+meta.Item2,preset,icon,WeaponNames:weaponNames));
        }
        foreach(var row in data.GetExcelSheet<BNpcBase>())
        {
            if(row.RowId==0||!Valid((int)row.ModelChara.RowId))continue;
            if(row.ModelChara.RowId==0&&row.BNpcCustomize.RowId==0)continue;
            try
            {
                var preset=ActorAppearance.FromBNpc(row);
                var labels=new HashSet<string>(StringComparer.Ordinal);
                if(npcs.TryGetValue(row.RowId,out var refs))foreach(var hint in refs)
                {
                    // A renamed/reassigned base row must not inherit old 7.57 labels.
                    if(hint.ModelId!=preset.ModelCharaId||hint.EquipId!=row.NpcEquip.RowId)continue;
                    if(hint.ModelId>0&&hints.TryGetValue(hint.ModelId,out var expected)&&models.TryGetRow((uint)hint.ModelId,out var actualModel))
                    {
                        bool sameResource=expected.Model==actualModel.Model&&expected.Base==actualModel.Base&&expected.Variant==actualModel.Variant
                            &&(expected.Code?.StartsWith("m")==true?actualModel.Type==3:expected.Code?.StartsWith("d")==true?actualModel.Type==2:true);
                        if(!sameResource)continue;
                    }
                    foreach(uint nameId in hint.NameIds??[])if(names.TryGetRow(nameId,out var named)&&!string.IsNullOrWhiteSpace(named.Singular.ToString()))labels.Add(named.Singular.ToString());
                    if(labels.Count==0&&!string.IsNullOrWhiteSpace(hint.ReferenceName))labels.Add(hint.ReferenceName+" [参考 7.57]");
                }
                string fallback=Fallback($"B:{row.RowId:D7}");if(fallback.Length>0)labels.Add(fallback);
                if(labels.Count==0)labels.Add($"未收录名称 / BNpc {row.RowId}");
                foreach(string label in labels)Add(preset.ModelCharaId,label,"怪物 / BNpc",row.RowId,row.NpcEquip.RowId,preset);
            }
            catch(Exception e){result.Issues.Add($"BNpc {row.RowId}: {e.GetType().Name}");}
        }
        var residents=data.GetExcelSheet<ENpcResident>();
        foreach(var row in data.GetExcelSheet<ENpcBase>())
        {
            if(row.RowId==0||!Valid((int)row.ModelChara.RowId))continue;
            try
            {
                var preset=ActorAppearance.FromENpc(row);
                if(preset.ModelCharaId==0&&((byte)preset.Customize.Race is <1 or >8||(byte)preset.Customize.Gender>1))continue;
                string name=residents.TryGetRow(row.RowId,out var named)?named.Singular.ToString():"";
                if(string.IsNullOrWhiteSpace(name))name=Fallback($"E:{row.RowId:D7}");
                if(string.IsNullOrWhiteSpace(name))name=$"未收录名称 / ENpc {row.RowId}";
                Add(preset.ModelCharaId,name,"NPC / ENpc",row.RowId,row.NpcEquip.RowId,preset);
            }
            catch(Exception e){result.Issues.Add($"ENpc {row.RowId}: {e.GetType().Name}");}
        }
        foreach(var row in data.GetExcelSheet<Mount>())if(row.RowId!=0&&row.ModelChara.RowId!=0)Add((int)row.ModelChara.RowId,row.Singular.ToString(),"坐骑 / Mount",row.RowId,0,null,row.Icon);
        foreach(var row in data.GetExcelSheet<Companion>())if(row.RowId!=0&&row.Model.RowId!=0)Add((int)row.Model.RowId,row.Singular.ToString(),"宠物 / Companion",row.RowId,0,null,row.Icon);
        Add(0,"人形 / Human","原始模型 / Raw",0,0,null);
        foreach(var row in models)if(row.RowId!=0&&Valid((int)row.RowId))Add((int)row.RowId,$"模型 / Model {row.RowId}","原始模型 / Raw",row.RowId,0,null);
        // Collapse byte-identical configurations, retaining every source ID for
        // Evercold EX6 monster appearances; listed only when the client has the ModelChara row.
        var monsterRows=data.GetExcelSheet<ModelChara>();
        foreach(var monster in EvercoldCharacterCatalog.Monsters())
        {
            if(monster.Model<=0||!monsterRows.TryGetRow((uint)monster.Model,out var monsterRow)||monsterRow.Model==0)continue;
            string label=monster.NameId!=0&&names.TryGetRow(monster.NameId,out var monsterName)
                &&!string.IsNullOrWhiteSpace(monsterName.Singular.ToString())
                ?monsterName.Singular.ToString():monster.Name;
            Add(monster.Model,label,string.IsNullOrWhiteSpace(monster.Group)?"怪物 / EX6":monster.Group,monster.Row,0,null,0,monster.Name);
        }
        // search/export. Different customize, gear, weapon or dye values stay separate.
        string PresetKey(ActorAppearance? value)
        {
            if(value is not {} a)return "raw";
            return Convert.ToHexString(System.Runtime.InteropServices.MemoryMarshal.AsBytes(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref a.Customize,1)))
                +Convert.ToHexString(System.Runtime.InteropServices.MemoryMarshal.AsBytes(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref a.Equipment,1)))
                +$":{a.Weapons.MainHand.Value}:{a.Weapons.OffHand.Value}:{a.Facewear}";
        }
        var merged=result.Entries.GroupBy(e=>(e.ModelId,e.Category,Name:e.Name.StartsWith("未收录")?"":e.Name,Key:PresetKey(e.Preset)))
            .Select(group=>{var first=group.First();var sources=group.Select(e=>e.SourceId).Distinct().OrderBy(x=>x).ToArray();return first with {SourceIds=string.Join(",",sources),SourceCount=sources.Length,Aliases=first.Aliases+" NpcEquip "+string.Join(",",group.Select(e=>e.EquipId).Distinct())};}).ToArray();
        result.Entries.Clear();result.Entries.AddRange(merged);
        result.Entries.Sort((a,b)=>{int order=a.ModelId.CompareTo(b.ModelId);if(order!=0)return order;order=string.Compare(a.Name,b.Name,StringComparison.Ordinal);return order!=0?order:a.SourceId.CompareTo(b.SourceId);});
        return result;
    }
}
