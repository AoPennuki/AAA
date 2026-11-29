// Host popup; search/filter/async population and clipping are the original Brio Selector<T>.
using System;
using System.Numerics;
using Brio.Resources;
using Brio.UI.Controls.Selectors;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Game;
namespace TimelineRecorder.Ui;
internal sealed class ModelCharaSearch(string id):Selector<ModelCatalogEntry>(id)
{
    public bool CarryWeapons=true;
    private int category,sort;
    private volatile int available,invalid;
    protected override SelectorFlags Flags=>SelectorFlags.AllowSearch|SelectorFlags.ShowOptions|SelectorFlags.AdaptiveSizing;
    protected override Vector2 MinimumListSize=>new(390,330);
    protected override float EntrySize=>ImGui.GetTextLineHeight()*4.2f;
    protected override void PopulateList(){var catalog=GameDataProvider.Instance.ActorModelCatalog;foreach(var entry in catalog.Entries)AddItem(entry);available=catalog.Entries.Count;invalid=catalog.Issues.Count;}
    protected override void DrawOptions()
    {
        ImGui.Checkbox(UiText.T("携带对应主副手","Include Matching Weapons"),ref CarryWeapons);
        ImGui.SameLine();ImGui.SetNextItemWidth(160);
        if(ImGui.Combo(UiText.T("分类","Category", "カテゴリ"),ref category,new[]{"全部 / All","怪物 / BNpc","NPC / ENpc","坐骑 / Mount","宠物 / Companion","原始模型 / Raw"},6))UpdateList();
        ImGui.SetNextItemWidth(160);
        if(ImGui.Combo(UiText.T("排序","Sort", "並べ替え"),ref sort,new[]{"Model ID ↑","名称 / Name","来源 ID / Source ID"},3))UpdateList();
        ImGui.TextDisabled($"配置 {available} · 无效引用 {invalid}");
    }
    protected override void DrawItem(ModelCatalogEntry item,bool isHovered)
    {
        ImBrio.BorderedGameIcon("icon",item.Icon,"Images.UnknownIcon.png",flags:ImGuiButtonFlags.None,size:new Vector2(ImGui.GetTextLineHeight()*3));
        ImGui.SameLine();ImGui.TextUnformatted($"{item.Name}\nModel {item.ModelId} · {item.Category} {item.SourceId} ({item.SourceCount}) · Equip {item.EquipId}\n主手 {item.MainHand}  副手 {item.OffHand}");
        if(isHovered)ImGui.SetTooltip($"{item.Name}\nModel {item.ModelId} · {item.ModelCode}\n{item.Category} {item.SourceId} · NpcEquip {item.EquipId}\n主手 {item.MainHand}\n副手 {item.OffHand}\n{item.WeaponNames}");
    }
    protected override bool Filter(ModelCatalogEntry item,string search)
    {
        string[] categories={"","怪物 / BNpc","NPC / ENpc","坐骑 / Mount","宠物 / Companion","原始模型 / Raw"};
        return (category==0||item.Category==categories[category])&&(string.IsNullOrWhiteSpace(search)||item.SearchText.Contains(search,StringComparison.InvariantCultureIgnoreCase));
    }
    protected override int Compare(ModelCatalogEntry a,ModelCatalogEntry b)
    {
        int primary=sort==0?a.ModelId.CompareTo(b.ModelId):sort==2?a.SourceId.CompareTo(b.SourceId):0;
        if(primary!=0)return primary;
        bool unknownA=a.Name.StartsWith("未收录"),unknownB=b.Name.StartsWith("未收录");
        if(unknownA!=unknownB)return unknownA?1:-1;
        int value=string.Compare(a.Name,b.Name,StringComparison.Ordinal);if(value!=0)return value;
        value=a.ModelId.CompareTo(b.ModelId);if(value!=0)return value;
        value=string.Compare(a.Category,b.Category,StringComparison.Ordinal);return value!=0?value:a.SourceId.CompareTo(b.SourceId);
    }
}
