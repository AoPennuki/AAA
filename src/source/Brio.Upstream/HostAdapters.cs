using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using Brio.Resources.Sheets;

namespace Brio.Game.Actor {
 public static class ActionTimelineService {
  public enum ActionTimelineSlots : int { Base=0, UpperBody=1, Facial=2, Add=3, Lips=7, Parts1=8, Parts2=9, Parts3=10, Parts4=11, Overlay=12 }
 }
}
namespace Brio.Resources {
 public sealed class GameDataProvider {
  private readonly IDataManager? data;
  private readonly Lumina.GameData? sourceData;
  internal Lumina.GameData GameData => data?.GameData ?? sourceData!;
  internal string? CacheDirectory { get; private set; }
  internal bool CanCacheGameFiles => data?.HasModifiedGameDataFiles != true;
  private readonly object worldCatalogGate = new();
  private TimelineRecorder.Game.WorldModelMapCatalog? worldCatalog;
  internal TimelineRecorder.Game.WorldModelMapCatalog WorldCatalog
  {
   get { lock (worldCatalogGate) return worldCatalog ??= new(this); }
  }
  private readonly System.Threading.CancellationTokenSource worldIndexLifetime = new();
  internal System.Threading.CancellationToken WorldIndexToken => worldIndexLifetime.Token;
  internal System.Threading.Tasks.Task? WorldIndexTask { get; private set; }
  internal void StartWorldIndex()
  {
   lock (worldCatalogGate)
   {
    if (worldIndexLifetime.IsCancellationRequested || WorldIndexTask is { IsFaulted: false }) return;
    var token = worldIndexLifetime.Token;
    WorldIndexTask = System.Threading.Tasks.Task.Run(() => WorldCatalog.BuildAssemblyDirectoryAsync(token), token);
    _ = WorldIndexTask.ContinueWith(task => TimelineRecorder.Game.SceneObjectLog.Debug(
     $"World model index: {task.Exception?.GetBaseException().Message}"), System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
   }
  }
  internal void StopWorldIndex() => worldIndexLifetime.Cancel();
  public static GameDataProvider Instance { get; private set; } = null!;
  // Defer sheet access until the original selector populates its entries.
  public ExcelSheet<BrioActionTimeline> ActionTimelines => GetExcelSheet<BrioActionTimeline>();
  private Brio.Resources.Extra.ModelDatabase? models;
  private TimelineRecorder.Game.ModelCatalog? actorModels;
  public TimelineRecorder.Game.ModelCatalog ActorModelCatalog=>actorModels??=TimelineRecorder.Game.ModelCatalog.Build(this);
  private Brio.Game.Actor.Appearance.HumanData? human;
  public Brio.Resources.Extra.ModelDatabase ModelDatabase => models ??= new(new ResourceProvider(), this);
  private Brio.Resources.Extra.FurnitureDatabase? furniture;
  public Brio.Resources.Extra.FurnitureDatabase FurnitureDatabase => furniture ??= new(this);
  public Brio.Game.Actor.Appearance.HumanData HumanData => human ??= new(GetFileBytes("chara/xls/charamake/human.cmp"));
  public bool FileExists(string path)=>data!=null?data.FileExists(path):sourceData!.FileExists(path);
  private TimelineRecorder.Game.ModelAnimationIndex? modelAnimationIndex;
  public TimelineRecorder.Game.ModelAnimationIndex ModelAnimationIndex=>modelAnimationIndex??=new(this);
  private TimelineRecorder.Game.AnimationTimingIndex? animationTimingIndex;
  public TimelineRecorder.Game.AnimationTimingIndex AnimationTimingIndex=>animationTimingIndex??=new(this);
  private readonly object pathGate=new();
  private Brio.Resources.Extra.PathDatabase? paths;
  public Brio.Resources.Extra.PathDatabase PathDatabase {get {lock(pathGate)return paths??=new(this);}}
  internal System.Threading.Tasks.Task<T?> GetFileAsync<T>(string path, System.Threading.CancellationToken cancellation)
      where T : Lumina.Data.FileResource, new()
  {
   cancellation.ThrowIfCancellationRequested();
   return data != null ? data.GetFileAsync<T>(path, cancellation) : System.Threading.Tasks.Task.FromResult(sourceData!.GetFile<T>(path));
  }
  public byte[] GetFileBytes(string path) => (data != null ? data.GetFile(path) : sourceData!.GetFile(path))!.Data;
  private GameDataProvider(IDataManager manager) { data=manager; }
  private GameDataProvider(Lumina.GameData game) { sourceData=game; }
  public static void Initialize(IDataManager manager, string? cacheDirectory = null) =>
   Instance=new GameDataProvider(manager) { CacheDirectory = cacheDirectory };
  public static void Initialize(Lumina.GameData game, string? cacheDirectory = null) =>
   Instance=new GameDataProvider(game) { CacheDirectory = cacheDirectory };
  public ExcelSheet<T> GetExcelSheet<T>() where T:struct,IExcelRow<T> => data!=null?data.GetExcelSheet<T>():sourceData!.Excel.GetSheet<T>();
 }
 public sealed class ResourceProvider {
  public T GetResourceDocument<T>(string name) {
   using var stream = typeof(ResourceProvider).Assembly.GetManifestResourceStream("Brio." + name)
    ?? throw new System.IO.FileNotFoundException(name);
   return System.Text.Json.JsonSerializer.Deserialize<T>(stream)!;
  }
 }
}
namespace Brio.UI.Theming {
 public static class UIConstants { public static uint GizmoRed => 0xff4d4dff; public const uint Transparent = 0; }
 public static class ThemeManager { public static Theme CurrentTheme { get; } = new(); public sealed class Theme { public TextTheme Text { get; }=new(); public AccentTheme Accent { get; }=new(); } public sealed class TextTheme { public uint Text => ImGui.GetColorU32(ImGuiCol.Text); } public sealed class AccentTheme { public uint AccentColor => ImGui.GetColorU32(ImGuiCol.CheckMark); } }
}
namespace Brio.UI.Controls.Core { internal static class NamespaceAnchor {} }
namespace Brio.UI.Controls.Stateless {
 public static partial class ImBrio {
  public static ITextureProvider Textures = null!;
  public static void BlurPopup() { }
  public static void BlurWindow(ImGuiWindowFlags flags) { }
  public static void VerticalPadding(float height) => ImGui.Dummy(new Vector2(0,height));
  public static float GetRemainingWidth() => ImGui.GetContentRegionAvail().X;
  public static float GetLineHeight() => ImGui.GetFrameHeight();
  public static void AttachToolTip(string text) { if(ImGui.IsItemHovered()) ImGui.SetTooltip(text); }

 }
}

namespace Brio.UI.Controls.Stateless {
 internal sealed class UIManager {
  public static UIManager Instance { get; } = new();
  public ITextureProvider TextureProvider => ImBrio.Textures;
 }
 internal sealed class ResourceProvider {
  public static ResourceProvider Instance { get; } = new();
  public Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap GetResourceImage(string name) =>
   ImBrio.Textures.GetFromManifestResource(typeof(ResourceProvider).Assembly, "Brio."+name).GetWrapOrEmpty();
 }
}
