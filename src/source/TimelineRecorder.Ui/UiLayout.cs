using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;

namespace TimelineRecorder.Ui;
internal static class UiLayout
{
    internal static float ButtonLabelWidth(string label) =>
        MathF.Ceiling(ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2);

    internal static void SameLineIfButtonFits(float width)
    {
        float right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + width <= right)
            ImGui.SameLine();
    }

    internal static UiLayoutPreferences Current { get; private set; } = new();
    internal static bool HasSaved { get; private set; }
    internal static string SavedStartupMode { get; private set; } = "mini";
    internal static string Status { get; private set; } = "";
    private static readonly HashSet<string> restoredFolds=new(),restoredWindows=new();
    private static string? filePath;
    private static IPluginLog? log;
    internal static void Initialize(string directory,IPluginLog pluginLog)
    {
        filePath=Path.Combine(directory,"UiLayout.json");log=pluginLog;
        SceneObjectPickerPreferences.Initialize(directory, pluginLog);
        Current=new();HasSaved=false;restoredFolds.Clear();restoredWindows.Clear();
        try{if(File.Exists(filePath)){Current=UiLayoutPreferences.Load(filePath);SavedStartupMode=Current.StartupMode;HasSaved=true;}}
        catch(Exception error){log.Warning(error,"Could not load AAA UI layout; using defaults.");}
    }
    private static string FoldKey(string label)=>ImGui.GetID(label).ToString("X8");
    private static void RestoreFold(string key)
    {
        if(restoredFolds.Add(key)&&Current.Folds.TryGetValue(key,out bool open))ImGui.SetNextItemOpen(open,ImGuiCond.Always);
    }
    internal static bool Header(string label,ImGuiTreeNodeFlags flags=ImGuiTreeNodeFlags.None,bool? initialOpen=null)
    {
        string key=FoldKey(label);
        if(!restoredFolds.Contains(key)&&!Current.Folds.ContainsKey(key)&&initialOpen.HasValue)ImGui.SetNextItemOpen(initialOpen.Value,ImGuiCond.Always);
        RestoreFold(key);
        bool open=ImGui.CollapsingHeader(label,flags);Current.Folds[key]=open;return open;
    }
    internal static bool Tree(string label)
    {
        string key=FoldKey(label);RestoreFold(key);
        bool open=ImGui.TreeNode(label);Current.Folds[key]=open;return open;
    }
    internal static void RestoreWindow(string id)
    {
        if(!restoredWindows.Add(id)||!Current.Windows.TryGetValue(id,out var frame)||!frame.IsValid)return;
        var viewport=ImGui.GetMainViewport();
        Vector2 size=Vector2.Min(new(frame.Width,frame.Height),viewport.Size);
        Vector2 position=Vector2.Clamp(new(frame.X,frame.Y),viewport.Pos,viewport.Pos+Vector2.Max(Vector2.Zero,viewport.Size-size));
        ImGui.SetNextWindowPos(position,ImGuiCond.Always);ImGui.SetNextWindowSize(size,ImGuiCond.Always);
    }
    internal static void ObserveWindow(string id)
    {
        Vector2 position=ImGui.GetWindowPos(),size=ImGui.GetWindowSize();
        Current.Windows[id]=new(){X=position.X,Y=position.Y,Width=size.X,Height=size.Y};
    }
    internal static void Save()
    {
        try{if(filePath==null)throw new InvalidOperationException("UI layout path is unavailable.");Current.Save(filePath);SavedStartupMode=Current.StartupMode;HasSaved=true;Status=UiText.T("界面配置已保留，下次打开时恢复。","Layout saved for the next session.");}
        catch(Exception error){Status=UiText.T("界面配置保存失败：","Could not save layout: ")+error.Message;log?.Warning(error,"Could not save AAA UI layout.");}
    }
}
