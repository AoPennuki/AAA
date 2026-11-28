using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

if (args.Length != 2) throw new ArgumentException("Expected the runtime folder and the CN Dalamud SDK folder.");
var runtime = Path.GetFullPath(args[0]);
var sdk = Path.GetFullPath(args[1]);
var entry = Path.Combine(runtime, "AAA.dll");
var resolver = new AssemblyDependencyResolver(entry);
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    var path = resolver.ResolveAssemblyToPath(name) ?? Path.Combine(sdk, name.Name + ".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};

var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(entry);
Check(assembly.GetName().Name == "AAA", "Wrong main assembly identity.");
var resources = assembly.GetManifestResourceNames().ToHashSet();
Check(!resources.Overlaps(["AAA.ModelNameHints.json", "AAA.BoneNames.json", "AAA.VfxPaths758.json",
    "Brio.Images.LegacyTattoo.png", "TimelineRecorder.Assets.kofi_symbol.png"]), "Excluded distribution resources are embedded.");
Check(resources.IsSupersetOf(["Brio.Data.WorldObjectPaths.json.gz", "AAA.KtisisExpressions758.json",
    "TimelineRecorder.Assets.support_cup.png"]), "Retained distribution resources are missing.");
var referenceReader = assembly.GetType("TimelineRecorder.Game.LocalReferenceData", throwOnError: true)!;
var referenceFlags = BindingFlags.Static | BindingFlags.NonPublic;
var readLocal = referenceReader.GetMethod("Read", referenceFlags)!.MakeGenericMethod(typeof(Dictionary<string, string>));
var config = Directory.CreateTempSubdirectory("aaa-distribution-probe-");
try
{
    referenceReader.GetMethod("Initialize", referenceFlags)!.Invoke(null, [config.FullName, null]);
    Check(readLocal.Invoke(null, ["ModelNameHints.json"]) is null, "Missing local data did not fall back.");
    var boneNames = assembly.GetType("TimelineRecorder.Ui.BoneNames", throwOnError: true)!;
    var boneNameMode = assembly.GetType("TimelineRecorder.Ui.BoneNameMode", throwOnError: true)!;
    Check(boneNames.GetMethod("Get", referenceFlags)!.Invoke(null, ["j_test", Enum.Parse(boneNameMode, "Chinese")]) is "j_test",
        "Missing local translations did not fall back to the original bone name.");
    var localPath = Path.Combine(config.FullName, "ModelNameHints.json");
    File.WriteAllText(localPath, "{\"key\":\"label\"}");
    Check(readLocal.Invoke(null, ["ModelNameHints.json"]) is Dictionary<string, string> local && local["key"] == "label",
        "Optional local data was not read.");
    File.WriteAllText(localPath, "{");
    Check(readLocal.Invoke(null, ["ModelNameHints.json"]) is null, "Invalid local data did not fall back.");
}
finally
{
    config.Delete(recursive: true);
}
Console.WriteLine("PASS redistributed resources, optional local reference data and original bone-name fallback.");
var types = assembly.GetTypes();
Check(types.Where(type => type.GetInterfaces().Any(contract => contract.FullName == "Dalamud.Plugin.IDalamudPlugin"))
    .Select(type => type.FullName).SequenceEqual(new[] { "TimelineRecorder.Plugin" }), "Wrong Dalamud plugin entry.");
Check(!types.Any(type => type.Namespace?.StartsWith("HMSync", StringComparison.Ordinal) == true ||
    type.Namespace?.StartsWith("Aaa.MapStage", StringComparison.Ordinal) == true ||
    type.Namespace?.StartsWith("Aaa.MapAdditionalContent", StringComparison.Ordinal) == true ||
    type.Namespace?.StartsWith("TimelineRecorder.Mirror", StringComparison.Ordinal) == true ||
    type.Name is "MirrorActorInput" or "MirrorActorOutput" or "ReceivedMirrorPose" or "MirrorRoleAssignment" or
        "LoadedMapLayers" or "LocalMapLayerCatalog" or "LocalMapLayerRequest" or "MapStyleView"),
    "An excluded runtime feature was compiled.");
var memberNames = types.SelectMany(type => type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic |
    BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)).Select(member => member.Name).ToHashSet();
Check(!memberNames.Overlaps(["DrawLocalMapLayers", "DrawLocalMapDiagnostics", "DrawMapStyles", "DrawMapMirror",
    "DrawPrimaryMapStage", "DrawActorMirror", "DrawMirrorRoom", "UpdateLoadedMapLayers", "TryPlayMirror", "ReadMirrorRig"]),
    "An excluded map or mirror menu, callback, or editor endpoint was compiled.");
Check(memberNames.IsSupersetOf(["DrawWorldWorkspaceTools", "DrawWorld", "PreviewWorld", "UpdateIndoorFurnitureCopy", "TryPlay"]),
    "A retained world, furniture, or VFX tool was removed.");
var dll = File.ReadAllBytes(entry);
foreach (var label in new[] { "地图图层（只读）", "Map Layers (Read Only)", "布景图层诊断", "Stage Layer Diagnostics", "角色镜像", "Actor Mirror" })
    Check(dll.AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes(label)) < 0, $"Excluded UI label: {label}");
Check(!assembly.GetManifestResourceNames().Any(name => name.StartsWith("HMSync.", StringComparison.Ordinal) ||
    name.StartsWith("HMapSync.", StringComparison.Ordinal) || name.StartsWith("AAA.Mirror", StringComparison.Ordinal)),
    "An excluded resource was embedded.");
Check(!assembly.GetReferencedAssemblies().Any(name => name.Name?.StartsWith("AaaMirror.", StringComparison.Ordinal) == true ||
    name.Name is "HMSync" or "MessagePack"), "An excluded dependency was referenced.");
Check(!Directory.EnumerateFiles(runtime, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Any(name =>
    name?.StartsWith("AaaMirror.", StringComparison.OrdinalIgnoreCase) == true ||
    name is "datachannel.dll" or "HMSync.dll"), "An excluded transport or plugin is packaged.");

var controller = assembly.GetType("TimelineRecorder.Recording.TimelineController", throwOnError: true)!;
Check(controller.GetMethod("TryRemoveActorWorkspaceEntry", BindingFlags.Instance | BindingFlags.NonPublic) != null,
    "The actor row removal entry was lost.");
var panel = assembly.GetType("TimelineRecorder.Ui.DirectorPropertiesPanel", throwOnError: true)!;
var panelInstance = panel.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
    .Single().Invoke([null, null, null]);
var visibilityFields = new[] { "showCameraRoute", "showRootPath", "showAllActorPaths", "showScenePaths", "showAllScenePaths" }
    .Select(name => panel.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!).ToArray();
var handleFields = new[] { "showCameraRouteHandles", "showRootAxes", "showSceneAxes" }
    .Select(name => panel.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!).ToArray();
var rootMove = panel.GetField("moveRootSceneHandles", BindingFlags.Instance | BindingFlags.NonPublic)!;
var rootRotate = panel.GetField("rotateRootSceneHandles", BindingFlags.Instance | BindingFlags.NonPublic)!;
var setAll = panel.GetMethod("SetAllViewportPaths", BindingFlags.Instance | BindingFlags.NonPublic)!;
Check(visibilityFields.All(field => field.GetValue(panelInstance) is false), "Viewport paths were enabled on startup.");
Check(rootMove.GetValue(panelInstance) is false && rootRotate.GetValue(panelInstance) is false, "Root editing operations were enabled on startup.");
setAll.Invoke(panelInstance, [true]);
Check(visibilityFields.Concat(handleFields).All(field => field.GetValue(panelInstance) is true) &&
    rootMove.GetValue(panelInstance) is true, "Show All did not enable every path and usable transform handles.");
setAll.Invoke(panelInstance, [false]);
Check(visibilityFields.Concat(handleFields).All(field => field.GetValue(panelInstance) is false),
    "Hide All did not disable every path and transform handles.");
rootMove.SetValue(panelInstance, false);
rootRotate.SetValue(panelInstance, true);
setAll.Invoke(panelInstance, [true]);
Check(rootMove.GetValue(panelInstance) is false && rootRotate.GetValue(panelInstance) is true,
    "Show All overwrote a user's rotation-only operation.");
using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(runtime, "AAA.json")));
Check(manifest.RootElement.GetProperty("InternalName").GetString() == "TimelineRecorder", "Wrong plugin configuration identity.");
Check(File.Exists(Path.Combine(runtime, "AAA.deps.json")) && File.Exists(Path.Combine(runtime, "images", "icon.png")),
    "The dependency manifest or plugin icon is missing.");
Console.WriteLine("PASS AAA.dll identity, one plugin entry, retained director tools, and no map or mirror modules, entry points, or menu labels.");
Console.WriteLine("PASS paths default off; bulk toggles paths and handles without overriding an enabled transform operation.");

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}
