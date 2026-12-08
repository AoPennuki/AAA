using System.Security.Cryptography;
using System.Text.Json;
using Aaa.MapAdditionalContent;
using Lumina;
using Aaa.MapStageRebuild;

if (args is ["--duty-coverage", var dutySqpack, var dutyOutput])
{
    MapCoverageProbe.RunDuty(dutySqpack, dutyOutput);
    return;
}

if (args is ["--coverage", var sqpack, var output])
{
    MapCoverageProbe.Run(sqpack, output);
    return;
}

if (args.Length != 2) throw new ArgumentException("Pass SqPack and report output paths.");
const string lvb = "bg/ex5/01_xkt_x6/twn/x6t1/level/x6t1.lvb";
const string lgb = "bg/ex5/01_xkt_x6/twn/x6t1/level/bg.lgb";
const uint battle = 280670;
var battleRequest = HmsSceneLoadPlan.LoadStage(new(1213, lvb), 1186);
var pathOnlyRequest = HmsSceneLoadPlan.LoadStage(new(0, lvb), 1186);
if (battleRequest != new HmsSceneLoadPlan.Request(1213, null) ||
    pathOnlyRequest != new HmsSceneLoadPlan.Request(1186, lvb))
    throw new InvalidOperationException("The HMapSync load-stage route was not preserved.");
Console.WriteLine("PASS original HMapSync real-territory and path-only load planning.");
var game = new GameData(args[0], new LuminaOptions { CacheFileResources = false });
var filters = new SceneAsset(Read(lvb)).Filters();
var root = new SceneAsset(Read(lgb), readRenderPlacements: true).GroupLayers().Single(layer => layer.FileId == 280968);
if (root.Includes(battle) || !root.Includes(276487) || !filters.Any(entry => entry is { Key: battle, Territory: 1213 }))
    throw new InvalidDataException("Solution Nine filter map differs from the inspected sample.");
var placement = root.Instances.Single(instance => instance.Key == 10399297 && instance.Type == 6);
if (placement.Prefab == null) throw new InvalidDataException("Missing original aftermath shared group.");

var groups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
var types = new SortedDictionary<int, int>();
int rootsWithCollision = 0;
int budget = 5000;
Walk(placement.Prefab, []);
var dressing = SolutionNineAftermath.Read(Read);
Expect(dressing.RootPlacement == placement.Transform && dressing.RootPlacement.Rotation == System.Numerics.Vector3.Zero &&
    dressing.RootPlacement.Scale == System.Numerics.Vector3.One,
    "City aftermath plan retains the exact installed SGB position, rotation and scale");
var city = new LoadedScene(lvb, 1, SolutionNineAftermath.CityFilter);
var aftermathEntry = new PlacementEntry(new(lgb, root.Group, root.FileId, placement.Key), placement.Prefab, placement.Transform);
var cityOverlayPhase = new AdditionalPhase(lvb, city.NativeFilter, city.NativeFilter, [aftermathEntry], RestoresNativeOverlay: true);
var backend = new OverlayProbeScene(city);
var overlayLoader = new AdditionalContentLoader(backend, TimeProvider.System);
Expect(overlayLoader.Begin(city, cityOverlayPhase with { RestoresNativeOverlay = false }) == LoadState.Failed &&
    backend.Created == 0, "Same-filter creation requires an explicit native overlay phase");
Expect(overlayLoader.Begin(city, cityOverlayPhase) == LoadState.Ready && backend.Created == 1 &&
    backend.Visible && overlayLoader.Restore() && backend.Released == 1 && !backend.Visible,
    "One same-filter authored group can be published and released without touching the base scene");
var presentNative = new OverlayProbeScene(city) { NativePresent = true };
Expect(new AdditionalContentLoader(presentNative, TimeProvider.System).Begin(city, cityOverlayPhase) == LoadState.Failed &&
    presentNative.Created == 0 && presentNative.Released == 0, "An already native scene cannot create a duplicate overlay");
var publishFailure = new OverlayProbeScene(city) { RefusePublish = true };
Expect(new AdditionalContentLoader(publishFailure, TimeProvider.System).Begin(city, cityOverlayPhase) == LoadState.Failed &&
    publishFailure.Created == 1 && publishFailure.Released == 1,
    "A publish failure releases the prepared overlay");
var deferredCleanup = new OverlayProbeScene(city) { RefusePublish = true, RefuseRelease = true };
var retryLoader = new AdditionalContentLoader(deferredCleanup, TimeProvider.System);
Expect(retryLoader.Begin(city, cityOverlayPhase) == LoadState.Failed && retryLoader.HasBatch &&
    retryLoader.Begin(city, cityOverlayPhase) == LoadState.Failed && deferredCleanup.Created == 1,
    "A pending cleanup blocks a second overlay creation");
deferredCleanup.RefuseRelease = false;
deferredCleanup.RefusePublish = false;
Expect(retryLoader.Restore() && deferredCleanup.Released == 1 && !retryLoader.HasBatch &&
    !deferredCleanup.Visible && deferredCleanup.Created == 1,
    "Finishing cleanup leaves the scene empty until another explicit request");
Expect(retryLoader.Begin(city, cityOverlayPhase) == LoadState.Ready && deferredCleanup.Created == 2 &&
    retryLoader.Restore() && deferredCleanup.Released == 2,
    "An explicit retry after confirmed cleanup can publish and release the authored overlay");
var absent = dressing.Models.Select(part => part.Resource).Distinct(StringComparer.OrdinalIgnoreCase)
    .Where(path => !game.FileExists(path)).ToArray();
if (dressing.Models.Length == 0 || absent.Length != 0)
    throw new InvalidDataException($"Aftermath inputs incomplete: models={dressing.Models.Length} nonzero visibility fields={dressing.NonzeroVisibilityFields} absent={string.Join(", ", absent.Take(12))}.");
Console.WriteLine($"Compiled {dressing.Models.Length} models with {dressing.NonzeroVisibilityFields} nonzero raw visibility fields.");

const string elysion = "bg/ex4/04_uvs_u5/evt/u5e3/level/u5e3.lvb";
var cold = ColdStageLayoutProof.Read(elysion, 267809, 268557, Read);
var elysionStages = ColdStageLayoutProof.ReadCatalog(elysion, Read);
var elysionOptions = elysionStages.Choices(267809, 1073, 0);
Expect(elysionStages.Stages.Any(stage => stage.Key == 267809) &&
    elysionOptions.Contains(268557u) &&
    elysionStages.Between(267809, 268557)?.Incoming.Any(layer => layer.Name == "u5e3_v6_gmc00") == true &&
    elysionStages.Between(267809, 267809) == null && elysionStages.Between(267809, uint.MaxValue) == null,
    "Current-map stage discovery uses native filter keys with distinct geometry and rejects unknown keys");
var cityStages = ColdStageLayoutProof.ReadCatalog(lvb, Read);
Expect(!cityStages.Choices(276487, 1186, 0).Contains(battle),
    "Solution Nine city cannot select the separate battle territory through same-map loading");
var overlay = new ColdStageLayoutProof.ModelRoot(6, placement.Key);
var overlayStage = cityStages.Between(battle, 276487) ??
    throw new InvalidDataException("Cannot derive the installed shared-group stage.");
Expect(overlayStage.Incoming.Any(layer => layer.ModelRoots.Contains(overlay)),
    "The installed Solution Nine aftermath group qualifies through its authored SGB model descendants");
var overlayLayer = overlayStage.Incoming.Single(layer => layer.ModelRoots.Contains(overlay));
var groupOnly = overlayStage with { Incoming = overlayStage.Incoming.Select(layer => layer with
    { ModelRoots = layer == overlayLayer ? [overlay] : [] }).ToArray() };
var withoutPrefabModel = Fixture(groupOnly.Common.Concat(groupOnly.Incoming))
    .Select(layer => layer with { ActiveModelRoots = layer.ActiveModelRoots.Where(root => root != overlay).ToHashSet() }).ToArray();
var beforeOverlay = new ColdStageLayoutProof.Capture(lvb, 30, battle, Fixture(groupOnly.Common.Concat(groupOnly.Outgoing)));
var afterOverlay = new ColdStageLayoutProof.Capture(lvb, 31, 276487, withoutPrefabModel);
Expect(ColdStageLayoutProof.Compare(groupOnly, beforeOverlay, afterOverlay) == ColdStageLayoutProof.Result.ModelNotObserved,
    "A shared-group layer without a verified visible child does not prove new geometry");
Expect(ColdStageLayoutProof.Compare(groupOnly, beforeOverlay, afterOverlay with
    { Layers = Fixture(groupOnly.Common.Concat(groupOnly.Incoming)) }) == ColdStageLayoutProof.Result.Confirmed,
    "A shared-group geometry witness can confirm a newly loaded instance");
const string x6f3 = "bg/ex5/01_xkt_x6/fld/x6f3/level/x6f3.lvb";
var x6f3Stages = ColdStageLayoutProof.ReadCatalog(x6f3, Read);
Expect(x6f3Stages.Stages.Any(stage => stage.Key == 278109) && x6f3Stages.Stages.Any(stage => stage.Key == 295696) &&
    x6f3Stages.Choices(278109, 1192, 0).Contains(295696u) && x6f3Stages.Choices(295696, 1192, 0).Contains(278109u),
    "Both installed Living Memory stages are discoverable from either authored filter");
var livingMemory = ColdStageLayoutProof.Read(x6f3, 278109, 295696, Read);
Expect(livingMemory.Incoming.Any(layer => layer.ModelRoots.Length != 0 || layer.StageContent.Length != 0) &&
    livingMemory.Outgoing.Any(layer => layer.ModelRoots.Length != 0 || layer.StageContent.Length != 0),
    "Living Memory has authored incoming and outgoing scenery");
var stageOnly = livingMemory with { Incoming = [livingMemory.Incoming[0] with
    { ModelRoots = [], StageContent = [new(4, 1234)] }] };
var livingBefore = new ColdStageLayoutProof.Capture(x6f3, 40, livingMemory.From,
    Fixture(livingMemory.Common.Concat(livingMemory.Outgoing)));
var livingAfter = new ColdStageLayoutProof.Capture(x6f3, 41, livingMemory.To,
    Fixture(stageOnly.Common.Concat(stageOnly.Incoming)));
Expect(ColdStageLayoutProof.Compare(stageOnly, livingBefore, livingAfter) == ColdStageLayoutProof.Result.Confirmed &&
    ColdStageLayoutProof.Compare(stageOnly, livingBefore, livingAfter with
    { Layers = livingAfter.Layers.Select(layer => layer with { ActiveStageContent = [] }).ToArray() }) ==
        ColdStageLayoutProof.Result.StageContentNotObserved,
    "A stage with no incoming models still requires an active authored stage object");
var cutsceneProfiles = new[] {
    (Resource: "bg/ex2/02_est_e3/evt/e3e4/level/e3e4.lvb", Origin: 133506u, Target: 133507u),
    (Resource: "bg/ex4/04_uvs_u5/evt/u5e2/level/u5e2.lvb", Origin: 265276u, Target: 265277u)
}.Select(sample =>
{
    var catalog = ColdStageLayoutProof.ReadCatalog(sample.Resource, Read);
    Expect(catalog.Stages.Count(stage => (stage.Key == sample.Origin || stage.Key == sample.Target) &&
        stage is { Territory: 0, Content: 0 }) == 2, $"{sample.Resource} contains two authored path-only filter records");
    return ColdStageLayoutProof.Read(sample.Resource, sample.Origin, sample.Target, Read);
}).ToArray();
Expect(cutsceneProfiles.All(profile => profile.Incoming.Any(layer => layer.ModelRoots.Length > 0)),
    "The alternate path-only phases contain native geometry additions");
Expect(cold is { Common.Length: 41, Outgoing.Length: 4, Incoming.Length: 7 } &&
    cold.Incoming.Any(layer => layer.Name == "u5e3_v6_gmc00" && layer.ModelRoots.Length > 0),
    "Installed CN Elysion data contains a distinct final-stage building layer");
var finalBuilding = new SceneAsset(Read("bg/ex4/04_uvs_u5/evt/u5e3/level/bg.lgb"), readRenderPlacements: true)
    .GroupLayers().Single(layer => layer.Name == "u5e3_v6_gmc00");
var finalModels = finalBuilding.Instances.Where(root => root.Type == 1).ToArray();
Expect(finalModels.Length > 0 && finalModels.All(root => root.RenderPath is { } path && game.FileExists(path)),
    "Final Elysion building layer resolves its model resources from installed SqPack");
var before = new ColdStageLayoutProof.Capture(elysion, 10, cold.From, Fixture(cold.Common.Concat(cold.Outgoing)));
var after = new ColdStageLayoutProof.Capture(elysion, 11, cold.To, Fixture(cold.Common.Concat(cold.Incoming)));
Expect(ColdStageLayoutProof.Compare(cold, before, after) == ColdStageLayoutProof.Result.Confirmed,
    "A recreated layout matching every required layer and a new active model passes the offline fixture");
Expect(ColdStageLayoutProof.Compare(cold, before, after with { Generation = before.Generation }) == ColdStageLayoutProof.Result.SameGeneration,
    "Changing visibility within the same layout generation cannot pass as a cold load");
Expect(ColdStageLayoutProof.Compare(cold, before, after with { Filter = before.Filter }) == ColdStageLayoutProof.Result.WrongFilter,
    "A different active filter cannot pass");
Expect(ColdStageLayoutProof.Compare(cold, before, after with { Layers = Fixture(cold.Common.Skip(1).Concat(cold.Incoming)) }) ==
    ColdStageLayoutProof.Result.CommonLayerMissing, "A lost common layer is rejected");
Expect(ColdStageLayoutProof.Compare(cold, before, after with { Layers = Fixture(cold.Common.Concat(cold.Incoming).Concat(cold.Outgoing)) }) ==
    ColdStageLayoutProof.Result.OldLayerRetained, "A merged A and B layout is rejected");
Expect(ColdStageLayoutProof.Compare(cold, before, after with { Layers = Fixture(cold.Common.Concat(cold.Incoming.Skip(1))) }) ==
    ColdStageLayoutProof.Result.TargetLayerMissing, "A missing target-only layer is rejected");
Expect(ColdStageLayoutProof.Compare(cold, before, after with { Layers = Fixture(cold.Common, false).Concat(Fixture(cold.Incoming)).ToArray() }) ==
    ColdStageLayoutProof.Result.CommonModelLost, "Common layers that disappear from the model readback are rejected");
Expect(ColdStageLayoutProof.Compare(cold, before, after with { Layers = Fixture(cold.Common).Concat(Fixture(cold.Incoming, false)).ToArray() }) ==
    ColdStageLayoutProof.Result.ModelNotObserved, "Matching layer IDs alone cannot pass without a new active model root");
var reverse = ColdStageLayoutProof.Read(elysion, cold.To, cold.From, Read);
Expect(ColdStageLayoutProof.Compare(reverse, after, before with { Generation = 12 }) == ColdStageLayoutProof.Result.Confirmed,
    "The return stage must restore the actual source layer set in a new generation");

var shared = cold.Common.First(layer => layer.ModelRoots.Length != 0);
var extra = cold.Incoming.First(layer => layer.ModelRoots.Length != 0);
var additive = new ColdStageLayoutProof.Catalog(elysion,
    [new(cold.From, 1073, 0, [shared]), new(cold.To, 1073, 0, [shared, extra])]);
Expect(additive.Between(cold.From, cold.To) != null && additive.Between(cold.To, cold.From) != null,
    "Both authored phases are selectable when a model is present in just one phase");
var duplicate = new ColdStageLayoutProof.Catalog(elysion,
    [new(cold.From, 1073, 0, [shared]), new(cold.To, 1073, 0, [shared, extra]), new(300000, 1073, 0, [shared, extra])]);
Expect(duplicate.Choices(cold.From, 1073, 0).SequenceEqual(new[] { cold.From, cold.To }),
    "Distinct alternate phases appear once when several filters resolve to the same scenery");
Expect(duplicate.Choices(300000, 1073, 0).SequenceEqual(new[] { cold.From, 300000u }),
    "A native entry with an equivalent override retains its own original filter key");
var returnOnly = additive.Between(cold.To, cold.From, returningToOrigin: true) ??
    throw new InvalidDataException("No restore route for added-only geometry.");
var originCapture = new ColdStageLayoutProof.Capture(elysion, 20, cold.From, Fixture([shared]));
var loadedExtra = new ColdStageLayoutProof.Capture(elysion, 21, cold.To, Fixture([shared, extra]));
var restoredCapture = originCapture with { Generation = 22 };
Expect(ColdStageLayoutProof.Compare(returnOnly, loadedExtra, restoredCapture, originCapture) == ColdStageLayoutProof.Result.Confirmed,
    "Restoring an additive stage removes its extra layer and requires no new geometry");
Expect(ColdStageLayoutProof.Compare(returnOnly, loadedExtra, restoredCapture with { Layers = loadedExtra.Layers }, originCapture) ==
    ColdStageLayoutProof.Result.OldLayerRetained, "Leaving the extra geometry layer resident cannot confirm restoration");
Expect(ColdStageLayoutProof.Compare(returnOnly, loadedExtra with { Layers = Fixture([shared, extra], activeModels: false) },
    restoredCapture with { Layers = Fixture([shared], activeModels: false) }, originCapture) ==
    ColdStageLayoutProof.Result.OriginModelLost, "Losing the original model cannot confirm restoration even if the intermediate layout also lost it");

var collider = (Key: 1u, Type: (byte)1, Id: 1u, SubId: 0u);
var originalLayer = originCapture.Layers.Single() with { Colliders = new() { [collider] = (1, 1) } };
var previewLayer = originalLayer with { Colliders = new() { [collider] = (1, 0) } };
var savedNative = originCapture with { Layers = [originalLayer] };
var alteredPreview = loadedExtra with { Layers = [previewLayer, loadedExtra.Layers[1]] };
var restoredNative = savedNative with { Generation = restoredCapture.Generation };
Expect(ColdStageLayoutProof.Compare(returnOnly, alteredPreview, restoredNative, savedNative) ==
    ColdStageLayoutProof.Result.Confirmed, "A restored collider must match the native baseline even if the preview changed it");
Expect(ColdStageLayoutProof.Compare(returnOnly, alteredPreview, restoredNative with { Layers = [previewLayer] }, savedNative) ==
    ColdStageLayoutProof.Result.CollisionChanged, "Keeping the preview's collision state cannot confirm restoration");
Expect(ColdStageLayoutProof.Compare(returnOnly, alteredPreview with { Layers = [] }, restoredNative, savedNative) ==
    ColdStageLayoutProof.Result.Confirmed, "Restoration from a partial preview does not require the preview's layers to have loaded");

var evidence = new
{
    Evidence = "Installed SqPack only. Client creation and visual verification NOT RUN.",
    Lvb = lvb, Lgb = lgb, Filters = filters, LayerId = root.FileId, LayerGroup = root.Group, LayerKey = root.Key,
    RootPlacement = placement, SharedGroups = groups, LeafTypes = types, ModelRecordsWithCollision = rootsWithCollision, RenderModels = dressing.Models.Length, dressing.NonzeroVisibilityFields,
    ElysionColdStage = cold, ElysionFinalBuildingModelCount = finalModels.Length, ElysionSameMapChoiceKeys = elysionOptions,
    CutscenePathPhases = cutsceneProfiles, LivingMemoryPhases = livingMemory,
};
File.WriteAllText(args[1], JsonSerializer.Serialize(evidence,
    new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
Console.WriteLine($"Original aftermath {placement.Prefab}, {groups.Count} group resources, leaves " +
    string.Join(", ", types.Select(type => $"{type.Key}:{type.Value}")) + $", model collision fields: {rootsWithCollision}");

byte[] Read(string path) => game.GetFile(path)?.Data ?? throw new FileNotFoundException(path);

static ColdStageLayoutProof.LoadedLayer[] Fixture(IEnumerable<ColdStageLayoutProof.Layer> layers, bool activeModels = true) =>
    layers.Select(layer => new ColdStageLayoutProof.LoadedLayer(layer.Id, activeModels ? layer.ModelRoots.ToHashSet() : [])
    {
        ActiveStageContent = layer.StageContent.ToHashSet()
    }).ToArray();

static void Expect(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
    Console.WriteLine("PASS " + message);
}

void Walk(string path, HashSet<string> ancestors)
{
    if (ancestors.Count >= 4 || !ancestors.Add(path)) throw new InvalidDataException("Invalid nesting in " + path);
    var data = Read(path);
    groups[path] = Convert.ToHexString(SHA256.HashData(data));
    foreach (var instance in new SceneAsset(data, readRenderPlacements: true).PrefabLayers().SelectMany(layer => layer.Instances))
    {
        if (--budget < 0) throw new InvalidDataException("Original group is too large.");
        if (instance.Prefab is { } resource) Walk(resource, ancestors);
        else
        {
            types[instance.Type] = types.GetValueOrDefault(instance.Type) + 1;
            if (instance.HasModelCollision) rootsWithCollision++;
        }
    }
    ancestors.Remove(path);
}

sealed class OverlayProbeScene(LoadedScene scene) : IAdditiveScene
{
    public LoadedScene? Current => scene;
    public bool NativePresent { get; init; }
    public bool RefusePublish { get; set; }
    public bool RefuseRelease { get; set; }
    public int Created { get; private set; }
    public int Released { get; private set; }
    public bool Visible { get; private set; }

    public AssetState Observe(LoadedScene expected, InstanceKey key) => NativePresent ? AssetState.Visible : AssetState.Missing;
    public bool TryPrepareHidden(LoadedScene expected, PlacementEntry entry)
    {
        Created++;
        return true;
    }
    public LoadState PreparedState(LoadedScene expected, InstanceKey key) => LoadState.Ready;
    public bool TryPublish(LoadedScene expected, IReadOnlyList<InstanceKey> prepared, IReadOnlyList<InstanceKey> reveal)
    {
        Visible = !RefusePublish && prepared.Count == 1 && reveal.Count == 0;
        return Visible;
    }
    public bool TryRestore(LoadedScene expected, IReadOnlyList<InstanceKey> owned, IReadOnlyList<InstanceKey> revealed)
    {
        if (RefuseRelease) return false;
        Released += owned.Count;
        Visible = false;
        return true;
    }
}

