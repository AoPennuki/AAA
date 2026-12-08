using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Security.Cryptography;

bool packageOnly = args.Length == 4 && args[3] == "--package-only";
if (args.Length != 3 && !packageOnly)
    throw new ArgumentException("Expected AAA DLL, CN Dalamud SDK, HMapSync source directory and optional --package-only.");

var dll = Path.GetFullPath(args[0]);
var package = Path.GetDirectoryName(dll)!;
var sdk = Path.GetFullPath(args[1]);
var source = Path.GetFullPath(args[2]);
var context = AssemblyLoadContext.Default;
context.Resolving += (loader, name) =>
{
    foreach (var directory in new[] { package, sdk })
    {
        var path = Path.Combine(directory, name.Name + ".dll");
        if (File.Exists(path)) return loader.LoadFromAssemblyPath(path);
    }
    return null;
};

Check(!File.Exists(Path.Combine(package, "HMSync.dll")), "A standalone HMapSync DLL is present.");
var assembly = context.LoadFromAssemblyPath(dll);
var pluginEntries = assembly.GetTypes().Where(type => !type.IsAbstract &&
    type.GetInterfaces().Any(contract => contract.FullName is "Dalamud.Plugin.IDalamudPlugin" or "Dalamud.Plugin.IAsyncDalamudPlugin"))
    .Select(type => type.FullName).ToArray();
Check(pluginEntries.SequenceEqual(new[] { "TimelineRecorder.Plugin" }), "Expected one Dalamud plugin entry.");
var internalHost = assembly.GetType("HMSync.HMSyncPlugin", throwOnError: true)!;
Check(internalHost.IsNotPublic && typeof(IDisposable).IsAssignableFrom(internalHost), "HMapSync host isolation is missing.");

string[] resources = ["opcodes.min.json", "cutscene-quests.json", "cutscene-spawns.json", "weather-presets.json",
    "keyframe-sets.json", "bgm-attribution.json", "y6t1.debris-hide.txt", "x6t1.debris-hide.txt",
    "Features/CutsceneDressing/cutscene-dressings.json", "Features/CutsceneDressing/cutscene-dressings-lab.json"];
Check(assembly.GetManifestResourceNames().Count(name => name.StartsWith("HMSync.", StringComparison.Ordinal)) ==
    resources.Length, "Unexpected HMapSync resource count.");
foreach (var resource in resources)
{
    var name = "HMSync." + resource.Replace('/', '.');
    using var embedded = assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException(name);
    using var original = File.OpenRead(Path.Combine(source, resource));
    Check(SHA256.HashData(embedded).SequenceEqual(SHA256.HashData(original)), $"Resource differs: {name}");
}
Check(File.ReadAllBytes(Path.Combine(package, "LICENSES", "HMapSync-AGPL-3.0.txt"))
    .SequenceEqual(File.ReadAllBytes(Path.Combine(source, "LICENSE"))), "HMapSync license is missing or differs.");

if (packageOnly)
{
    using var endpoint = assembly.GetManifestResourceStream("AAA.MirrorRelayEndpoint") ??
        throw new InvalidDataException("The production relay endpoint is absent.");
    using var reader = new StreamReader(endpoint);
    Console.WriteLine($"Package entry {pluginEntries[0]}, MVID {assembly.ManifestModule.ModuleVersionId:D}, " +
        $"{resources.Length} matching HMapSync resources, relay {reader.ReadToEnd().Trim()}");
    return;
}

var catalogType = assembly.GetType("HMSync.Features.CutsceneDressing.DressingCatalog", throwOnError: true)!;
var constructor = catalogType.GetConstructors().Single(candidate => candidate.GetParameters().Length == 1);
var log = DispatchProxy.Create(constructor.GetParameters()[0].ParameterType, typeof(NullLog));
var catalog = constructor.Invoke([log]);
var count = (int)catalogType.GetProperty("Count")!.GetValue(catalog)!;
Check(count > 0, "The compiled HMapSync catalog is empty.");
Console.WriteLine($"PASS single AAA plugin entry, {resources.Length} original embedded resources, AGPL notice, {count} upstream dressing records.");

if (assembly.GetType("Aaa.MapStageRebuild.MapNativeStageQa") is { } map)
{
    const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    var observe = map.GetMethod("ObserveScene", members)!;
    var origin = map.GetField("origin", members)!;
    var pending = map.GetField("pending", members)!;
    var view = map.GetProperty("Current", members)!;
    var sceneType = assembly.GetType("TimelineRecorder.Game.LoadedMapLayers+Scene", throwOnError: true)!;
    var snapshot = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(origin.FieldType);
    var loader = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
        assembly.GetType("HMSync.Services.ZoneLoadService", throwOnError: true)!);
    var driver = map.GetConstructors(members).Single().Invoke([loader, null, null, null]);
    var city = Activator.CreateInstance(sceneType, [1186u, 856u, false]);
    var photoMode = Activator.CreateInstance(sceneType, [1186u, 856u, true]);
    var battle = Activator.CreateInstance(sceneType, [1213u, 856u, false]);
    long Generation() => (long)view.PropertyType.GetProperty("Generation")!.GetValue(view.GetValue(driver))!;

    observe.Invoke(driver, [city]);
    origin.SetValue(driver, snapshot);
    long initial = Generation();
    observe.Invoke(driver, [city]);
    Check(Generation() == initial && ReferenceEquals(origin.GetValue(driver), snapshot), "A settled map lost its origin.");
    observe.Invoke(driver, [photoMode]);
    observe.Invoke(driver, [city]);
    Check(Generation() > initial && ReferenceEquals(origin.GetValue(driver), snapshot), "GPose lost the map origin.");
    observe.Invoke(driver, [null]);
    Check(origin.GetValue(driver) == null, "An unarmed loading transition retained the prior origin.");

    observe.Invoke(driver, [city]);
    origin.SetValue(driver, snapshot);
    pending.SetValue(driver, pending.FieldType.GetConstructors(members).Single(ctor => ctor.GetParameters().Length == 4)
        .Invoke([snapshot, 280670u, false, long.MaxValue]));
    observe.Invoke(driver, [null]);
    observe.Invoke(driver, [battle]);
    Check(ReferenceEquals(origin.GetValue(driver), snapshot), "A staged transition lost its original map on a different territory.");
    Check(view.PropertyType.GetProperty("Resource")!.GetValue(view.GetValue(driver)) == null, "A new territory published an old map view.");
    Console.WriteLine("PASS actual managed map scope invalidates stale views, resets ordinary travel, and preserves staged return and GPose.");

    if (pluginEntries.Length == 1 && assembly.GetType(pluginEntries[0]!)!.GetInterfaces()
        .Any(type => type.FullName == "Dalamud.Plugin.IAsyncDalamudPlugin"))
    {
        var zone = loader.GetType();
        var stage = assembly.GetType("HMSync.Services.CutsceneStageService", true)!;
        var scope = assembly.GetType("HMSync.Compatibility.SceneCreationOverride", true)!;
        var runtime = assembly.GetType("TimelineRecorder.PluginRuntime", true)!;
        const BindingFlags methods = members | BindingFlags.Static;
        IEnumerable<MethodBase> Calls(Type owner, string name)
        {
            foreach (var sourceMethod in owner.GetMethods(methods).Where(m => m.Name == name))
                foreach (var method in MethodReferences(sourceMethod))
                {
                    yield return method;
                    if (method.Name.StartsWith("<" + name + ">", StringComparison.Ordinal))
                        foreach (var nested in MethodReferences(method)) yield return nested;
                }
        }
        void Edge(Type owner, string method, Type callee, string target) =>
            Check(Calls(owner, method).Any(call => call.DeclaringType == callee && call.Name == target),
                $"Missing compiled call {owner.Name}.{method} -> {callee.Name}.{target}");
        Edge(map, "Dispatch", zone, "LoadCurrentMapPhase");
        Edge(map, "Dispatch", zone, "Revert");
        Edge(zone, "LoadCurrentMapPhase", stage, "LoadStage");
        Edge(zone, "LoadCurrentMapPhase", zone, "LoadZone");
        Edge(zone, "LoadZone", zone, "DispatchCurrentMapPhase");
        Edge(zone, "Revert", zone, "RestoreCurrentMapPhase");
        Edge(zone, "RestoreCurrentMapPhase", zone, "DispatchCurrentMapPhase");
        Edge(zone, "DispatchCurrentMapPhase", zone, "InvokeZoneOriginal");
        Edge(zone, "InvokeZoneOriginal", scope, "Invoke");
        Check(Calls(zone, "InvokeZoneOriginal").Any(call => call.Name == "get_Original"), "No original native LoadZone dispatcher");
        Check(Calls(zone, "CreateSceneDetour").Any(call => call.Name == "get_Original"), "No original native CreateScene entry");
        Check(!Calls(map, "Dispatch").Any(call => call.Name == "ArmQaNaturalTransition"), "An immediate click was routed to natural travel.");
        var runtimeCtor = runtime.GetConstructors(members).Single();
        Check(MethodReferences(runtimeCtor).Any(call => call.IsConstructor && call.DeclaringType == zone) &&
            !TokenOperands(runtimeCtor).Any(item => item.Op == OpCodes.Ldstr &&
                runtimeCtor.Module.ResolveString(item.Token) == "AAA_R39_HMAPSYNC_NATURAL_LOAD_QA"),
            "The QA game runtime must instantiate the native scene loader without the legacy map environment flag.");
        var selector = zone.GetNestedType("PhaseSelector", BindingFlags.NonPublic)!;
        const string background = "ex5/01_xkt_x6/fld/x6f3/level/x6f3";
        object Pick(uint raw, uint effective) =>
            zone.GetMethod("PhaseOptions", methods)!.Invoke(null,
                [background, Activator.CreateInstance(selector, [1192u, background, raw, effective])])!;
        var alternate = Pick(295696, 295696);
        var follow = Pick(0, 278109);
        var rawFilter = follow.GetType().GetProperty("LoadFilter", methods)!;
        Check((uint)rawFilter.GetValue(alternate)! == 295696 && (uint)rawFilter.GetValue(follow)! == 0,
            "The alternate key or original territory-selected raw zero was lost.");
        Console.WriteLine("PASS compiled immediate-stage dispatch, original native scene callbacks, original raw-zero restore and active async plugin entry.");

        var stageConstructor = map.GetConstructors(members).Single();
        var stageLog = DispatchProxy.Create(stageConstructor.GetParameters()[2].ParameterType, typeof(NullLog));
        var returnDriver = stageConstructor.Invoke([loader, null, stageLog, (Func<bool>)(() =>
            throw new InvalidOperationException("Readback retry attempted to prepare another native load."))]);
        var visit = zone.GetField("mapPhaseVisit", members)!;
        visit.SetValue(loader, System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(visit.FieldType));
        var result = zone.GetProperty("CurrentPhaseResult", members)!;
        object restoredResult = Enum.Parse(result.PropertyType, "Restored");
        result.SetValue(loader, restoredResult);

        object livingMemory = Activator.CreateInstance(sceneType, [1192u, 862u, false])!;
        var snapshotType = origin.FieldType;
        object Snapshot(long generation, uint raw, uint effective, uint layoutTerritory)
        {
            var item = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(snapshotType);
            snapshotType.GetProperty("Scene")!.SetValue(item, livingMemory);
            snapshotType.GetProperty("Resource")!.SetValue(item, $"bg/{background}.lvb");
            snapshotType.GetProperty("Generation")!.SetValue(item, generation);
            snapshotType.GetProperty("Filter")!.SetValue(item, raw);
            snapshotType.GetProperty("EffectiveFilterKey")!.SetValue(item, effective);
            snapshotType.GetProperty("NativeLayoutTerritory")!.SetValue(item, layoutTerritory);
            return item;
        }
        uint originalFilter = 278109, alternateFilter = 295696;
        var original = Snapshot(1, 0, originalFilter, 1192);
        var preview = Snapshot(2, alternateFilter, alternateFilter, 0);
        var restored = Snapshot(3, 0, originalFilter, 1192);
        var timedOut = pending.FieldType.GetConstructors(members).Single(ctor => ctor.GetParameters().Length == 4)
            .Invoke([preview, originalFilter, true, 20_000L]);
        pending.SetValue(returnDriver, timedOut);
        map.GetMethod("FailPending", members)!.Invoke(returnDriver, [timedOut, restoredResult, 20_000L]);
        Check(pending.GetValue(returnDriver) == null, "The previous restore readback did not time out.");
        map.GetMethod("Dispatch", members)!.Invoke(returnDriver, [null, restored, original, originalFilter, new[] { originalFilter, alternateFilter }, null, 25_000L]);
        var retry = pending.GetValue(returnDriver);
        Check(retry != null && ReferenceEquals(pending.FieldType.GetProperty("Before")!.GetValue(retry), preview) &&
            (long)pending.FieldType.GetProperty("Deadline")!.GetValue(retry)! == 45_000L &&
            Equals(result.GetValue(loader), restoredResult),
            "The restore retry lost the pre-return snapshot or attempted another native load.");
        Console.WriteLine("PASS retry after native restore timeout continues verifying the previous preview without another native load.");
    }
}

static IEnumerable<MethodBase> MethodReferences(MethodBase source)
{
    foreach (var item in TokenOperands(source))
        if (item.Op.OperandType == OperandType.InlineMethod && source.Module.ResolveMethod(item.Token,
            source.DeclaringType?.GetGenericArguments(), source.IsGenericMethod ? source.GetGenericArguments() : null) is { } target)
            yield return target;
}

static IEnumerable<(OpCode Op, int Token)> TokenOperands(MethodBase source)
{
    var opcodes = typeof(OpCodes).GetFields(BindingFlags.Static | BindingFlags.Public)
        .Select(field => (OpCode)field.GetValue(null)!).ToDictionary(code => (ushort)code.Value);
    var il = source.GetMethodBody()?.GetILAsByteArray() ?? [];
    for (int cursor = 0; cursor < il.Length;)
    {
        ushort value = il[cursor++];
        if (value == 0xfe) value = (ushort)(0xfe00 | il[cursor++]);
        var opcode = opcodes[value];
        if (opcode.OperandType is OperandType.InlineMethod or OperandType.InlineString)
            yield return (opcode, BitConverter.ToInt32(il, cursor));
        cursor += opcode.OperandType switch
        {
            OperandType.InlineNone => 0,
            OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
            OperandType.InlineVar => 2,
            OperandType.InlineI8 or OperandType.InlineR => 8,
            OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, cursor),
            _ => 4
        };
    }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}

public class NullLog : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
}
