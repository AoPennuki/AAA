using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Brio.Resources;
using Lumina.Excel.Sheets;
namespace TimelineRecorder.Game;
public sealed record ModelAnimationProof(ushort Id,string Key,string Group,string Tmb,string Pap,string[] Motions);
public sealed record ModelAnimationSet(string ModelCode,HashSet<ushort> Ids,Dictionary<ushort,string> Names)
{
    public Dictionary<ushort,ModelAnimationProof> Evidence {get;init;}=new();
    public Dictionary<string,int> Rejected {get;init;}=new();
}
public sealed class ModelAnimationIndex
{
    private sealed record Row(ushort Id,string Key,byte Mode,string? Code,bool Resident);
    private sealed record AnimationHint(uint Id, string Key, string Name);
    private sealed class AnimationReference
    {
        public AnimationHint[] Animations { get; set; } = [];
    }

    private readonly GameDataProvider data;
    private readonly Row[] rows;
    private readonly HashSet<ushort> templateIds;
    private readonly Dictionary<ushort,string> names=new();
    private readonly Dictionary<string,string> concreteNames=new(StringComparer.Ordinal);
    private readonly Dictionary<string,HashSet<string>?> sharedMotions=new(StringComparer.Ordinal);
    private readonly Dictionary<string,ModelAnimationSet> cache=new(StringComparer.Ordinal);
    private readonly Queue<string> cacheOrder=new();
    private readonly object gate=new();
    private static readonly Regex ModelCode=new(@"(?:^|/)([mdc][0-9]{4})(?:/|$)",RegexOptions.Compiled);
    public ModelAnimationIndex(GameDataProvider data)
    {
        this.data=data;
        var timelines=data.ActionTimelines;
        rows=timelines.Where(r=>r.RowId>0&&r.RowId<=ushort.MaxValue&&!string.IsNullOrEmpty(r.Key.ToString()))
            .Select(r=>{string key=r.Key.ToString();var match=ModelCode.Match(key);return new Row((ushort)r.RowId,key,r.ActionTimelineIDMode,match.Success?match.Groups[1].Value:null,r.Resident);}).ToArray();
        templateIds=rows.Where(r=>r.Key.Contains('[')).Select(r=>r.Id).ToHashSet();
        void AddName(uint id,string name)
        {
            if(id==0||id>ushort.MaxValue||string.IsNullOrWhiteSpace(name))return;
            ushort key=(ushort)id;
            if(!names.TryGetValue(key,out var existing))names[key]=name;
            else if(!existing.Split('、').Contains(name)&&existing.Length<160)names[key]=existing+"、"+name;
        }
        foreach(var action in data.GetExcelSheet<Lumina.Excel.Sheets.Action>())
        {
            string name=action.Name.ToString();if(string.IsNullOrWhiteSpace(name))continue;AddName(action.AnimationEnd.RowId,name);
            AddName(action.AnimationStart.ValueNullable?.Name.RowId??0,name+"（读条）");
            AddName(action.ActionTimelineHit.RowId,name+"（命中）");
        }
        var reference = LocalReferenceData.Read<AnimationReference>("ModelNameHints.json");
        foreach (var hint in reference?.Animations ?? [])
        {
            if (hint == null || hint.Id > ushort.MaxValue || names.ContainsKey((ushort)hint.Id)
                || !timelines.TryGetRow(hint.Id, out var row) || row.Key.ToString() != hint.Key) continue;
            names[(ushort)hint.Id] = hint.Name ?? row.Key.ToString();
        }
        foreach(var row in rows.Where(r=>r.Code!=null))if(names.TryGetValue(row.Id,out var label))concreteNames.TryAdd(row.Key,label);
    }
    private byte[]? Read(string path)=>data.FileExists(path)?data.GetFileBytes(path):null;
    private HashSet<string>? Motions(string key,bool shared)
    {
        if(shared&&sharedMotions.TryGetValue(key,out var saved))return saved;
        var bytes=Read("chara/action/"+key+".tmb");
        var result=bytes==null?null:ClientAnimationResourceReader.ReadTmbMotions(bytes);
        if(shared)sharedMotions[key]=result;
        return result;
    }
    private static string Group(string key,IEnumerable<string> motions)
    {
        string words=key+" "+string.Join(" ",motions);
        if(new[]{"cast","charge","sp_a_","sp_b_","sp_c_"}.Any(words.Contains))return "蓄力 / 读条";
        if(new[]{"emote","interact","event","sit","chair","pose","dance"}.Any(words.Contains))return "交互 / 生活";
        return key.StartsWith("mon_sp/",StringComparison.Ordinal)||key.StartsWith("human_sp/",StringComparison.Ordinal)?"模型技能":"基础 / 战斗";
    }
    public ModelAnimationSet ForModel(int modelId)
    {
        // Only immutable resource metadata is read here. The UI runs this on a
        // worker, like Brio's selector population; no actor pointers are touched.
        lock(gate)
        {
            if(modelId<=0||!data.GetExcelSheet<ModelChara>().TryGetRow((uint)modelId,out var model)||model.Type is not (2 or 3))return new("",new(),new());
            string kind=model.Type==3?"monster":"demihuman",code=(model.Type==3?"m":"d")+model.Model.ToString("0000");
            int variant=Math.Max(1,(int)model.AnimationVariant);
            string root=$"chara/{kind}/{code}/animation/a{variant:0000}/",cacheKey=root;
            if(cache.TryGetValue(cacheKey,out var cached))return cached;
            var proofs=new Dictionary<ushort,ModelAnimationProof>();var rejected=new Dictionary<string,int>();
            void Reject(string reason)=>rejected[reason]=rejected.GetValueOrDefault(reason)+1;
            var paps=new Dictionary<string,PapAnimationMetadata?>(StringComparer.Ordinal);
            PapAnimationMetadata? Pap(string path)
            {
                if(paps.TryGetValue(path,out var value))return value;
                var bytes=Read(path);value=bytes==null?null:ClientAnimationResourceReader.ReadPap(bytes);
                if(value!=null&&(value.ModelId!=model.Model||value.ModelType!=(model.Type==3?1:2)))value=null;
                return paps[path]=value;
            }
            string residentPath=root+$"bt_common/resident/{kind}.pap";
            var resident=Pap(residentPath);
            foreach(var row in rows)
            {
                if(row.Code!=null&&row.Code!=code){Reject("other_model");continue;}
                string key=row.Key.Replace("[SKL_ID]",code,StringComparison.Ordinal);
                if(key.Contains('[')){Reject("unsupported_template");continue;}
                bool shared=row.Code==null&&!row.Key.Contains('[');
                // VFXEditor ActionRowPap.ToPap supplies the resident/common/ws
                // layout. Template rows (e.g. 3201) resolve a model-specific PAP
                // even when their native IDMode is zero.
                string directPath=root+"bt_common/"+key+".pap";
                if(row.Mode==2&&key.StartsWith("ws/",StringComparison.Ordinal))directPath=root+key.Split('/')[1]+"/"+key+".pap";
                var pap=Pap(directPath);
                if(pap==null&&resident==null){Reject("missing_pap");continue;}
                var motions=Motions(key,shared);
                if(motions==null||motions.Count==0){Reject("no_verified_motion");continue;}
                bool residentAllowed=row.Mode==0||row.Resident||row.Code!=null||row.Key.Contains('[');
                bool Matches(string motion)=>pap?.Names.Contains(motion)==true||residentAllowed&&resident?.Names.Contains(motion)==true;
                if(!motions.All(Matches)){Reject("motion_not_in_model_pap");continue;}
                if(pap==null&&!residentAllowed){Reject("missing_pap");continue;}
                string proofPap=pap!=null?directPath:residentPath;
                proofs[row.Id]=new(row.Id,key,Group(key,motions),"chara/action/"+key+".tmb",proofPap,motions.OrderBy(x=>x,StringComparer.Ordinal).ToArray());
            }
            var labels=new Dictionary<ushort,string>();
            foreach(var proof in proofs.Values)
            {
                // Shared template IDs have different names for different models.
                // Prefer the concrete, current-client timeline with this exact key.
                if(concreteNames.TryGetValue(proof.Key,out var concrete))labels[proof.Id]=concrete;
                else if(!templateIds.Contains(proof.Id)&&names.TryGetValue(proof.Id,out var name))labels[proof.Id]=name;
            }
            var result=new ModelAnimationSet(code,proofs.Keys.ToHashSet(),labels){Evidence=proofs,Rejected=rejected};
            // Avoid retaining every model visited during a long editing session.
            if(cache.Count>=64)cache.Remove(cacheOrder.Dequeue());
            cache[cacheKey]=result;cacheOrder.Enqueue(cacheKey);return result;
        }
    }
}
