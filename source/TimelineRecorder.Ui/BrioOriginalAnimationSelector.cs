using System;
using Brio.UI.Controls.Selectors;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

// Hosts Brio's original selector in AAA and forwards its selected timeline.
internal static class BrioOriginalAnimationSelector
{
    private sealed class SearchState { public ModelScopedAnimationSelector? Selector; public bool StartOnSelect = true; }
    private static readonly SearchState baseSearch = new(), blendSearch = new(), keySearch = new(), blendKeySearch = new();
    internal static void Draw(ActorAnimationKeyframe frame, Action apply, bool blend = false,int modelId=0,bool addKeyOnDoubleClick=false)
    {
        var search = addKeyOnDoubleClick?(blend?blendKeySearch:keySearch):blend ? blendSearch : baseSearch;
        var selector = search.Selector ??= new ModelScopedAnimationSelector((blend ? "aaa_blend_selector" : "aaa_animation_selector")+(addKeyOnDoubleClick?"_add_key":"")) { AllowBlending = blend };
        selector.SetModelContext(modelId);
        string prefix = (blend ? "aaa_brio_blend" : "aaa_brio_animation")+(addKeyOnDoubleClick?"_add_key":"");
        selector.DrawAsWindow();
        bool openSearch;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            openSearch = ImGui.Button($"{FontAwesomeIcon.Search.ToIconString()}###{prefix}_search");
        if (openSearch)
        {
            selector.Select(null, false);
            // Match Brio's base versus blend search mode to AAA's selected slot.
            selector.AllowBlending = blend || frame.Slot != 0;
            ImGui.OpenPopup(prefix + "_popup");
        }
        if (ImGui.BeginPopup(prefix + "_popup"))
        {
            if(!addKeyOnDoubleClick)ImGui.Checkbox(UiText.T("选择时播放动画", "Start Animation On Select"), ref search.StartOnSelect);
            selector.Draw();
            HandleSelection(search, frame, apply,addKeyOnDoubleClick);
            ImGui.EndPopup();
        }
        else if (selector.IsPinned) HandleSelection(search, frame, apply,addKeyOnDoubleClick);
    }
    private static void HandleSelection(SearchState search, ActorAnimationKeyframe frame, Action apply,bool forceApply=false)
    {
        var selector = search.Selector;
        if (selector?.SoftSelectionChanged == true && selector.SoftSelected is { } soft)
        { frame.ActionTimelineId = soft.TimelineId; frame.Slot = (uint)soft.Slot; }
        if (selector?.SelectionChanged == true && selector.Selected is { } selected)
        {
            frame.ActionTimelineId = selected.TimelineId; frame.Slot = (uint)selected.Slot;
            if (forceApply||search.StartOnSelect) apply();
            if (!selector.IsPinned) ImGui.CloseCurrentPopup();
        }
    }
}
