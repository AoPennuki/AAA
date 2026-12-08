#nullable enable
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;

namespace Brio.Resources.Extra
{
    // Host storage for the unchanged original Brio path selectors. Metadata is
    // optional; original path classification and selector code are retained.
    public sealed class PathData
    {
        public string Name {get;set;}="";
        public List<string> Tags {get;set;}=new();
        public static string Normalize(string path)=>path.Replace('\\','/').Trim().Trim('/').ToLowerInvariant();
        public static string FileName(string path)=>System.IO.Path.GetFileNameWithoutExtension(path);
    }
    public sealed class PathDatabase
    {
        private readonly Lazy<PathIndex> models;
        private readonly Lazy<PathIndex> vfx;
        public PathIndex Models => models.Value;
        public PathIndex Vfx => vfx.Value;
        public PathData? GetPathDataByPath(string path)=>null;
        public PathDatabase(GameDataProvider data)
        {
            models = new(() => Read(data, "MdlPaths"));
            vfx = new(() => Read(data, "AvfxPaths"));
        }
        private static PathIndex Read(GameDataProvider data, string field)
        {
            using var raw=typeof(PathDatabase).Assembly.GetManifestResourceStream("Brio.Data.WorldObjectPaths.json.gz")!;
            using var gzip=new GZipStream(raw,CompressionMode.Decompress);using var json=JsonDocument.Parse(gzip);
            var paths = json.RootElement.GetProperty(field).EnumerateArray().Select(x=>x.GetString()!);
            if (field == "AvfxPaths")
                paths = paths.Concat(TimelineRecorder.Game.EvercoldCharacterCatalog.VfxPaths());
            return PathIndex.FromLines(paths.Where(data.FileExists));
        }
    }
}
namespace Brio.UI.Controls.Stateless
{
    public static partial class ImBrio
    {
        public const string TooltipSeparator="\n";
        public static bool MultiComboBox(string id,List<string> options,ref HashSet<string> selected,float width,string empty)
        {
            bool changed=false;ImGui.SetNextItemWidth(width);
            if(ImGui.BeginCombo(id,selected.Count==0?empty:string.Join(", ",selected)))
            {
                foreach(string option in options)if(ImGui.Selectable(option,selected.Contains(option),ImGuiSelectableFlags.DontClosePopups))
                {if(!selected.Remove(option))selected.Add(option);changed=true;}
                ImGui.EndCombo();
            }
            return changed;
        }
    }
}
namespace TimelineRecorder.Game
{
    internal static class SceneObjectLog
    {
        internal static Dalamud.Plugin.Services.IPluginLog? Log;
        public static void Debug(string message)=>Log?.Debug(message);
        public static void Verbose(string message)=>Log?.Verbose(message);
    }
}
