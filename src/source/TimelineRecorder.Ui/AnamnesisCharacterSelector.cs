using System;
using System.IO;
using System.Numerics;
using Brio.UI.Controls.Selectors;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Game;
namespace TimelineRecorder.Ui;

// Uses the original Brio searchable/virtualized Selector control.
internal sealed class AnamnesisCharacterSelector(string id,AnamnesisCharacterLibrary library):Selector<string>(id)
{
    protected override Vector2 MinimumListSize=>new(360,300);
    protected override float EntrySize=>ImGui.GetTextLineHeight()*2;
    protected override SelectorFlags Flags=>SelectorFlags.AllowSearch;
    public string? Error {get;private set;}
    protected override void PopulateList()
    {
        try{foreach(var path in library.EnumerateFiles())AddItem(path);}
        catch(Exception e){Error=e.Message;}
    }
    protected override void DrawItem(string path,bool selected)
    {
        ImGui.TextUnformatted(Path.GetFileNameWithoutExtension(path));
        ImGui.TextDisabled(Path.GetRelativePath(library.DirectoryPath,Path.GetDirectoryName(path)!));
    }
    protected override void DrawTooltip(string path)=>ImGui.SetTooltip(path);
    protected override bool Filter(string path,string search)=>path.Contains(search,StringComparison.OrdinalIgnoreCase);
    protected override int Compare(string a,string b)=>string.Compare(a,b,StringComparison.OrdinalIgnoreCase);
}
