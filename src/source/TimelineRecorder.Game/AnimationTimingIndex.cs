#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Brio.Resources;
using Lumina.Excel.Sheets;

namespace TimelineRecorder.Game;

public sealed record AnimationClipTiming(float Duration, bool Loop, string Source)
{ public IReadOnlyList<TmbMotionTiming> Motions { get; init; }=Array.Empty<TmbMotionTiming>(); }
// Cached resource metadata reader. Retains small scalar results, never PAP bytes.
public sealed class AnimationTimingIndex(GameDataProvider data)
{
    private readonly object gate=new();
    private Dictionary<string,bool>? motionLoops;
    private Dictionary<(uint Slot, string Key), (ushort Id, bool ResidentDefault)>? timelineKeys;

    internal ushort FindObservedTimeline(uint slot, string key, int modelId, ushort known)
    {
        const string actionRoot = "chara/action/";
        if (key.StartsWith(actionRoot, StringComparison.Ordinal)) key = key[actionRoot.Length..];
        if (key.EndsWith(".tmb", StringComparison.Ordinal)) key = key[..^4];
        if (key.Length == 0) return 0;
        string? modelCode = modelId > 0 && data.GetExcelSheet<ModelChara>().TryGetRow((uint)modelId, out var model)
            ? model.Type switch { 2 => $"d{model.Model:0000}", 3 => $"m{model.Model:0000}", _ => null } : null;
        if (known != 0 && data.ActionTimelines.TryGetRow(known, out var row) && row.Slot == slot)
        {
            string declared = row.Key.ToString();
            if (declared == key || modelCode != null && declared.Replace("[SKL_ID]", modelCode, StringComparison.Ordinal) == key)
                return known;
        }
        lock (gate)
        {
            if (timelineKeys == null)
            {
                timelineKeys = new();
                foreach (var entry in data.ActionTimelines)
                {
                    string name = entry.Key.ToString();
                    if (entry.RowId is 0 or > ushort.MaxValue || name.Length == 0) continue;
                    var indexed = ((uint)entry.Slot, name);
                    bool residentDefault = entry.Slot == 0 && entry.ResidentPap == 2 && entry.Stance == 0;
                    if (!timelineKeys.TryGetValue(indexed, out var previous) || residentDefault && !previous.ResidentDefault)
                        timelineKeys[indexed] = ((ushort)entry.RowId, residentDefault);
                    else if (residentDefault == previous.ResidentDefault)
                        timelineKeys[indexed] = (0, residentDefault);
                }
            }
            if (timelineKeys.TryGetValue((slot, key), out var match)) return match.Id;
            return modelCode != null ? timelineKeys.GetValueOrDefault((slot,
                key.Replace("/" + modelCode + "/", "/[SKL_ID]/", StringComparison.Ordinal))).Id : (ushort)0;
        }
    }
    private readonly Dictionary<(ushort Id,int Model,ushort Human),AnimationClipTiming?> cache=new();
    private readonly Queue<(ushort,int,ushort)> order=new();
    public AnimationClipTiming? Get(ushort id,int modelId=0,ushort humanCode=101)
    {
        lock(gate)
        {
            var cacheKey=(id,modelId,humanCode);
            if(cache.TryGetValue(cacheKey,out var cached))return cached;
            if(motionLoops==null)
            {
                motionLoops=new(StringComparer.Ordinal);
                foreach(var motion in data.GetExcelSheet<MotionTimeline>())
                    if(!string.IsNullOrEmpty(motion.Filename.ToString()))motionLoops[motion.Filename.ToString()]=motion.IsLoop;
            }
            var result=Read(id,modelId,humanCode);
            if(cache.Count>=4096)cache.Remove(order.Dequeue());
            cache[cacheKey]=result;order.Enqueue(cacheKey);return result;
        }
    }
    private AnimationClipTiming? Read(ushort id,int modelId,ushort humanCode)
    {
        if(!data.ActionTimelines.TryGetRow(id,out var row))return null;
        string key=row.Key.ToString();if(string.IsNullOrEmpty(key))return null;
        bool rowLoop=row.IsLoop;
        string root=$"chara/human/c{humanCode:0000}/animation/a0001/";
        if(modelId>0&&data.GetExcelSheet<ModelChara>().TryGetRow((uint)modelId,out var model)&&model.Type is 2 or 3)
        {
            string code=(model.Type==3?"m":"d")+model.Model.ToString("0000");
            key=key.Replace("[SKL_ID]",code,StringComparison.Ordinal);
            root=$"chara/{(model.Type==3?"monster":"demihuman")}/{code}/animation/a{Math.Max(1,(int)model.AnimationVariant):0000}/";
        }
        if(key.Contains('['))return rowLoop?new(0,true,"ActionTimeline.IsLoop"):null;
        string path="chara/action/"+key+".tmb";
        if(!data.FileExists(path))return rowLoop?new(0,true,"ActionTimeline.IsLoop"):null;
        var timing=ClientAnimationTimingReader.ReadTmb(data.GetFileBytes(path));
        if(timing==null||timing.Conditional)return null;
        if(timing.Motions.Count>0)
        {
            float duration=0;
            foreach(var motion in timing.Motions)
            {
                // MotionTimeline is an override table, not an exhaustive motion
                // catalogue (e.g. shipped cbem_kneel has no row). Keep the
                // ActionTimeline flag unless an explicit motion override loops.
                bool loop=rowLoop||motionLoops!.GetValueOrDefault(motion.Name);
                if(loop)return new AnimationClipTiming(0,true,"MotionTimeline.IsLoop: "+motion.Name) {Motions=timing.Motions};
                if(motion.Duration<=0)return null;
                duration=Math.Max(duration,motion.Start+motion.Duration);
            }
            return duration>0?new AnimationClipTiming(duration,false,path+" / C010") {Motions=timing.Motions}:null;
        }
        if(rowLoop)return new(0,true,"ActionTimeline.IsLoop");
        // Some emotes delegate their motion to the PAP rather than an outer
        // C010. PapFile stores one embedded TMDH per named motion.
        string pap=root+"bt_common/"+key+".pap";
        if(row.ActionTimelineIDMode==2&&key.StartsWith("ws/",StringComparison.Ordinal))pap=root+key.Split('/')[1]+"/"+key+".pap";
        if(!data.FileExists(pap))return null;
        var durations=ClientAnimationTimingReader.ReadPapDurations(data.GetFileBytes(pap));
        if(durations==null||durations.Count==0)return null;
        foreach(string name in durations.Keys)
        {
            bool loop=motionLoops!.GetValueOrDefault(name);
            if(loop)return new(0,true,"MotionTimeline.IsLoop: "+name);
        }
        return new(durations.Values.Max(),false,pap+" / embedded TMDH");
    }
}
