// Original Brio selector supplies list population, search, clipping and selection.
// This host adds asynchronously verified native resource membership and groups.
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Brio.Resources;
using Brio.UI.Controls.Selectors;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Game;
namespace TimelineRecorder.Ui;
internal sealed class ModelScopedAnimationSelector(string id):ActionTimelineSelector(id)
{
    private int modelId=int.MinValue,group;
    private ModelAnimationSet? context;
    private Task<ModelAnimationSet>? pending;
    private string[] groups=Array.Empty<string>();
    private bool onlyModel,failed;
    public void SetModelContext(int value)
    {
        if(modelId==value)return;
        modelId=value;onlyModel=value!=0;context=null;group=0;groups=Array.Empty<string>();failed=false;
        pending=value>0?Task.Run(()=>GameDataProvider.Instance.ModelAnimationIndex.ForModel(value)):null;
        Select(null,false);UpdateList();
    }
    private ActionTimelineSelectorEntry Label(ActionTimelineSelectorEntry item)=>context?.Names.TryGetValue(item.TimelineId,out string? name)==true?item with {Name=name}:item;
    protected override bool Filter(ActionTimelineSelectorEntry item,string search)=>
        (!onlyModel||context?.Ids.Contains(item.TimelineId)==true)&&(group==0||context?.Evidence.GetValueOrDefault(item.TimelineId)?.Group==groups[group-1])&&base.Filter(Label(item),search);
    protected override void DrawItem(ActionTimelineSelectorEntry item,bool hovered)=>base.DrawItem(Label(item),hovered);
    protected override void DrawTooltip(ActionTimelineSelectorEntry item)=>base.DrawTooltip(Label(item));
    protected override void DrawOptions()
    {
        if(pending?.IsCompleted==true)
        {
            if(pending.IsCompletedSuccessfully){context=pending.Result;groups=context.Evidence.Values.Select(e=>e.Group).Distinct().OrderBy(x=>x,StringComparer.Ordinal).ToArray();}
            else{failed=true;_=pending.Exception;}
            pending=null;UpdateList();
        }
        if(modelId!=0)
        {
            if(ImGui.Checkbox(UiText.T("仅当前模型动画","Current Model Only"),ref onlyModel))UpdateList();
            ImGui.SameLine();ImGui.TextDisabled(pending!=null?UiText.T("读取客户端资源…","Reading client resources…"):failed?UiText.T("资源读取失败","Resource read failed"):$"{context?.ModelCode??"—"} · {context?.Ids.Count??0}");
            if(groups.Length>0){ImGui.SetNextItemWidth(160);var options=new[]{UiText.T("全部动作组","All Groups")}.Concat(groups).ToArray();if(ImGui.Combo(UiText.T("动作组","Group", "グループ"),ref group,options,options.Length))UpdateList();}
        }
        base.DrawOptions();
    }
}
