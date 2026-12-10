#nullable enable
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using Brio.Resources.Extra;
using Brio.UI.Controls.Selectors;
using Dalamud.Bindings.ImGui;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;
using TimelineRecorder.Recording;
using TimelineRecorder.Ui;

internal static partial class TrajectoryProbe
{
    internal static void VerifyWorldAssemblyPicker()
    {
        VerifySceneObjectPickerPreferences();
        VerifyWorldModelLoadChoice();
        VerifyWorldModelPartPointer();
        SceneAssemblyPartProbe.Verify();
        Check(WorldModelNames.FindVerified("bg/ex1/05_zon_z2/rad/z2r3/bgparts/z2r3_a0_moon1.mdl")?.Name.Contains("月") == true &&
            WorldModelNames.FindVerified(WorldModelNames.GrationModel)?.SearchTerms.Contains("Gration") == true,
            "the catalog resolves the original moon and the Gration by verified names and search aliases");
    }

    internal static void VerifyWorldAssemblyResources(string sqpack, string project)
    {
        using var game = new Lumina.GameData(sqpack, new Lumina.LuminaOptions
        {
            DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified,
            CacheFileResources = false
        });
        Brio.Resources.GameDataProvider.Initialize(game);
        var data = Brio.Resources.GameDataProvider.Instance;
        var catalog = new WorldModelMapCatalog(data);
        var entries = TimelineIo.LoadSceneProject(project).SceneObjects;
        var models = entries.Where(row => row.Path.Length != 0).ToArray();
        var parts = models.SelectMany(row => row.ModelParts ?? []).ToArray();
        Check(parts.Length == 240 && models.All(row => data.FileExists(row.Path)) && parts.All(part => data.FileExists(part.Path)),
            "all original project model and group resource paths, including every one of its 240 placements, exist in the installed game data");
        var chineseMaps = catalog.Maps.Where(map => map.Code == "f1t1" || map.Code == "f1t2").ToArray();
        Check(chineseMaps.Length == 2 && chineseMaps.All(map => map.Name.Contains("格里达尼亚")),
            "the installed game catalog distinguishes Gridania's New and Old districts in Chinese");
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        foreach (var entry in models.Where(row => row.ModelParts is { Length: > 0 }))
        {
            var matches = catalog.FindAssembliesAsync(entry.Path, stop.Token).GetAwaiter().GetResult();
            var expected = entry.ModelParts!;
            Check(matches.Layouts.Any(group => group.Parts.Length == expected.Length &&
                group.Parts.Zip(expected).All(pair => pair.First.Path == pair.Second.Path &&
                    pair.First.InitialDoorState == pair.Second.InitialDoorState &&
                    Vector3.DistanceSquared(pair.First.Position, pair.Second.Position) < 1e-6f &&
                    Vector3.DistanceSquared(pair.First.Scale, pair.Second.Scale) < 1e-6f &&
                    MathF.Abs(Quaternion.Dot(pair.First.Rotation, pair.Second.Rotation)) > .99999f)),
                $"the installed map reproduces {entry.Name} with its {expected.Length} ordered original placements and door settings");
        }
        Console.WriteLine($"CATALOG {catalog.IndexedMaps} indexed maps, {catalog.AssemblyModelPaths.Count()} resource paths");
    }

    internal static void VerifyAirshipAssemblies(string sqpack)
    {
        using var game = new Lumina.GameData(sqpack, new Lumina.LuminaOptions
        {
            DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified,
            CacheFileResources = false
        });
        Brio.Resources.GameDataProvider.Initialize(game);
        var data = Brio.Resources.GameDataProvider.Instance;
        var catalog = new WorldModelMapCatalog(data);
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        const string ark = "bg/ex1/05_zon_z2/rad/z2r3/bgparts/z2r3_i2_deta5.mdl";
        var arkLayouts = catalog.FindAssembliesAsync(ark, stop.Token).GetAwaiter().GetResult().Layouts;
        const int hullParts = 141, railParts = 96;
        var complete = arkLayouts.First();
        var hull = arkLayouts.Single(layout => layout.Name == WorldModelNames.ArkAirshipName + "（仅船体）");
        Check(complete is { Name: WorldModelNames.ArkAirshipFullName, IsVerified: true, PreferOnLoad: true } &&
            complete.Parts.Length == hullParts + railParts && complete.Parts.All(part => data.FileExists(part.Path)),
            "the first Dun Scaith airship layout has the complete structure and static deck railings");
        Check(hull.Parts.Length == hullParts && complete.Parts.Take(hullParts).SequenceEqual(hull.Parts),
            "every original hull placement retains its original scale, rotation and offset");
        var shipLayer = game.GetFile<LgbFile>(WorldModelNames.ArkAirshipLayer)!.Layers
            .Single(layer => layer.LayerId == WorldModelNames.ArkAirshipLayerId);
        var pivotOfHull = shipLayer.InstanceObjects.Select(Position).Aggregate(Vector3.Zero, (sum, position) => sum + position) / hullParts;
        var rails = complete.Parts.Skip(hullParts).ToArray();
        Check(rails.All(part => part.Path.EndsWith("_pol01.mdl") || part.Path.EndsWith("_pol02.mdl")) &&
            rails.Select(part => part.Position).Distinct().Count() == railParts &&
            rails.Count(part => (part.Position + pivotOfHull).Z < 409.63f) == 48 &&
            rails.Count(part => (part.Position + pivotOfHull).Z > 409.63f) == 48 &&
            rails.All(part => (part.Position + pivotOfHull).X is > 267 and < 332),
            "the original shared group contributes distinct static railing models along both edges of the long deck");
        var gration = catalog.FindAssembliesAsync(WorldModelNames.GrationModel, stop.Token).GetAwaiter().GetResult().Groups;
        Check(gration.FirstOrDefault()?.Path == WorldModelNames.GrationWithEffects &&
            data.FileExists(WorldModelNames.GrationWithEffects),
            "the full Gration map group is the first shared-group choice");

        var deck = catalog.FindAssembliesAsync(WorldModelNames.ArkAirshipDeck, stop.Token).GetAwaiter().GetResult().Layouts;
        Check(deck.FirstOrDefault() is { Name: WorldModelNames.ArkAirshipFullName, PreferOnLoad: true } longDeck &&
            longDeck.Parts.SequenceEqual(complete.Parts) &&
            longDeck.Parts.Any(part => part.Path == WorldModelNames.ArkAirshipDeck),
            "the long deck selects the complete Dun Scaith airship at the original scale");
        var selectedMap = catalog.Maps.Single(map => map.Code == "z2r3");
        var selected = catalog.ReadReferencesAsync(selectedMap, stop.Token).GetAwaiter().GetResult();
        Check(selected.LayersByModel?[WorldModelNames.ArkAirshipDeck].FirstOrDefault() is
            { Name: WorldModelNames.ArkAirshipFullName, PreferOnLoad: true },
            "the complete ship stays first in the dedicated Dun Scaith map catalog");

        var cloud = catalog.FindAssembliesAsync(WorldModelNames.CloudAirshipModel, stop.Token).GetAwaiter().GetResult();
        var mooring = cloud.Layouts.Single(layout => layout.Name == WorldModelNames.CloudAirshipMooring);
        const string source = "bg/ex1/03_abr_a2/fld/a2f1/level/bg.lgb";
        var layer = game.GetFile<LgbFile>(source)!.Layers.Single(item => item.LayerId == 104639);
        uint[] members = [5764406, 5764407, 5764408, 5764412, 5764413, 5764414, 5890418];
        var expected = layer.InstanceObjects.Where(item => members.Contains(item.InstanceId)).ToArray();
        var pivot = Position(expected.Single(item => item.InstanceId == 5764412));
        Check(mooring.IsVerified && mooring.Parts.Length == 7 && mooring.Parts.Zip(expected).All(pair =>
        {
            var (part, instance) = pair;
            string? path = instance.Object switch
            {
                LayerCommon.BGInstanceObject model => model.AssetPath,
                LayerCommon.SharedGroupInstanceObject group => group.AssetPath,
                _ => null,
            };
            var t = instance.Transform;
            return part.Path == path && data.FileExists(part.Path) &&
                part.Position == Position(instance) - pivot &&
                part.Scale == new Vector3(t.Scale.X, t.Scale.Y, t.Scale.Z) &&
                part.Rotation == Quaternion.CreateFromYawPitchRoll(t.Rotation.Y, t.Rotation.X, t.Rotation.Z);
        }), "the cloud ship mooring matches seven authored placements, including repeated anchors and excluding the terrain rock");
        var prefab = game.GetFile<SgbFile>(WorldModelNames.CloudAirshipGroup)!;
        var children = prefab.LayerGroups.SelectMany(group => group.Layers).SelectMany(item => item.InstanceObjects)
            .Select(item => item.Object).OfType<LayerCommon.BGInstanceObject>().ToArray();
        Check(cloud.Groups.Any(group => group.Path == WorldModelNames.CloudAirshipGroup) && children.Length == 41 &&
            children.All(child => data.FileExists(child.AssetPath)), "the cloud ship's standalone prefab retains all 41 native model placements");

        static Vector3 Position(LayerCommon.InstanceObject item) => new(item.Transform.Translation.X,
            item.Transform.Translation.Y, item.Transform.Translation.Z);
    }

    private static unsafe void VerifyWorldModelLoadChoice()
    {
        var directory = Directory.CreateTempSubdirectory("aaa-world-model-modal-");
        var log = DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, RootSourceProbe.NullProxy>();
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        const string nativeGroup = "bg/ffxiv/test/wall.sgb";
        try
        {
            SceneObjectPickerPreferences.Initialize(directory.FullName, log);
            foreach (var (groupsAvailable, layoutAvailable, directAirship, choiceIndex) in new[]
            {
                (false, false, false, 0), (true, false, false, 0),
                (false, true, false, 0), (true, true, false, 1),
                (false, true, true, 0),
            })
            {
                string modelPath = directAirship ? WorldModelNames.ArkAirshipDeck : "bg/ffxiv/test/wall.mdl";
                SceneObjectPickerPreferences.Remember(SceneObjectKind.Furniture);
                using var controller = ActorToolkitProbe.Create();
                var driver = new SceneDriver();
                controller.AttachSceneObjectDriver(driver);
                var tools = new DirectorSceneObjectTools(controller, new PluginWindow(controller, null!), new DirectorConsoleState());
                var pickerType = typeof(MapWorldModelSelector);
                var picker = (MapWorldModelSelector)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(pickerType);
                var catalog = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WorldModelMapCatalog));
                var map = new WorldModelMapCatalog.Map("bg/ffxiv/test", directAirship ? "z2r3" : "test", "Test Map", [], []);
                var first = new SceneModelPart(modelPath, Vector3.Zero, Quaternion.Identity, Vector3.One);
                var models = Enumerable.Range(0, directAirship ? 237 : 2).Select(i => first with { Position = Vector3.UnitX * i }).ToArray();
                var layout = new WorldModelMapCatalog.LayoutGroup(directAirship ? WorldModelNames.ArkAirshipFullName : "Wall layout",
                    "bg/ffxiv/test/level/bg.lgb", models) { PreferOnLoad = directAirship };
                var groups = new Dictionary<string, WorldModelMapCatalog.NativeGroup[]>();
                if (groupsAvailable) groups[modelPath] = [new(nativeGroup, 2)];
                var layouts = new Dictionary<string, WorldModelMapCatalog.LayoutGroup[]>();
                if (layoutAvailable) layouts[modelPath] = [layout];
                var references = new WorldModelMapCatalog.References([modelPath], groups, [], layouts);
                var selection = Activator.CreateInstance(pickerType.GetNestedType("Selection", BindingFlags.NonPublic)!,
                    fields | BindingFlags.Public, null, [map, references], null);
                pickerType.GetField("catalog", fields)!.SetValue(picker, catalog);
                pickerType.GetField("selection", fields)!.SetValue(picker, selection);
                pickerType.GetField("preview", fields)!.SetValue(picker, new WorldModelHoverPreview());
                typeof(WorldModelMapCatalog).GetField("owners", fields)!.SetValue(catalog,
                    new ConcurrentDictionary<string, WorldModelMapCatalog.Map?> { [modelPath] = map });

                var item = FakeItem(PathIndex.ParsePath(modelPath));
                string alias = "收藏的影之国飞艇";
                if (directAirship)
                {
                    pickerType.GetField("airshipAssembly", fields)!.SetValue(picker, item);
                    SceneObjectPickerPreferences.ToggleFavorite("assembly:dun-scaith-airship");
                    SceneObjectPickerPreferences.RenameFavorite("assembly:dun-scaith-airship", alias);
                }
                var selectorType = typeof(Selector<GamePathEntry>);
                selectorType.GetField("_id", fields)!.SetValue(picker, "part_catalog");
                selectorType.GetField("_search", fields)!.SetValue(picker, "");
                var rows = new List<GamePathEntry> { item };
                if (directAirship) rows.Insert(0, FakeItem(PathIndex.ParsePath(modelPath) with { DisplayName = "Deck" }));
                selectorType.GetField("_items", fields)!.SetValue(picker, rows);
                var task = selectorType.GetField("_taskQueue", fields)!;
                task.SetValue(picker, Task.CompletedTask);
                selectorType.GetField("_filteredAndSortedItems", fields)!.SetValue(picker, rows);
                typeof(GamePathSelector).GetField("<MinimumListSize>k__BackingField", fields)!.SetValue(picker, new Vector2(300, 300));
                foreach (string name in new[] { "_selectedExpansions", "_selectedSubtypes", "_selectedAssets" })
                    typeof(WorldObjectSelector).GetField(name, fields)!.SetValue(picker, new HashSet<string>());
                foreach (string name in new[] { "_expansionOptions", "_subtypeOptions", "_assetOptions" })
                    typeof(WorldObjectSelector).GetField(name, fields)!.SetValue(picker, new List<string>());
                if (directAirship)
                {
                    var update = selectorType.GetMethod("UpdateList", fields)!;
                    update.Invoke(picker, [false]);
                    ((Task)task.GetValue(picker)!).GetAwaiter().GetResult();
                    var filtered = (List<GamePathEntry>)selectorType.GetField("_filteredAndSortedItems", fields)!.GetValue(picker)!;
                    Check(filtered.Count == 2 && ReferenceEquals(filtered[0], item), "the favorited entire airship precedes the deck part");
                    selectorType.GetField("_search", fields)!.SetValue(picker, alias);
                    update.Invoke(picker, [false]);
                    ((Task)task.GetValue(picker)!).GetAwaiter().GetResult();
                    filtered = (List<GamePathEntry>)selectorType.GetField("_filteredAndSortedItems", fields)!.GetValue(picker)!;
                    Check(filtered.Count == 1 && ReferenceEquals(filtered[0], item), "the complete assembly is searchable by its saved favorite name");
                }
                var toolsType = typeof(DirectorSceneObjectTools);
                var selectedPath = toolsType.GetField("addScenePath", fields)!;
                var drawPicker = toolsType.GetMethod("DrawPathPicker", fields)!;
                var draw = toolsType.GetMethod("DrawWorldModelLoadChoice", fields)!;
                var context = ImGui.CreateContext();
                try
                {
                    var io = ImGui.GetIO();
                    io.IniFilename = null;
                    io.DisplaySize = new(1000, 700);
                    io.Fonts.AddFontDefault();
                    io.Fonts.Build();
                    Vector2 row = default, choiceRow = default;
                    bool childPopup = false;
                    Frame(Vector2.Zero, open: true);
                    Frame(Vector2.Zero);
                    Frame(Vector2.Zero);
                    Click(row);
                    if (directAirship)
                    {
                        Check(!childPopup && driver.Creates.Count == 1 &&
                            controller.SceneObjects is [{ Kind: SceneObjectKind.Model, ModelParts.Length: 237 }] &&
                            controller.SceneObjects[0].Name == alias,
                            "one click on the favorited airship loads all 237 parts with its favorite name and no modal");
                        continue;
                    }

                    Check((string?)selectedPath.GetValue(tools) == modelPath && !childPopup && controller.SceneObjects.Count == 0,
                        "one click on an ordinary model still selects the path without spawning");
                    Click(row);
                    Frame(Vector2.Zero);
                    if (!groupsAvailable && !layoutAvailable)
                    {
                        Check(!childPopup && controller.SceneObjects is [{ Kind: SceneObjectKind.Model, ModelParts: null }],
                            "double-clicking a standalone model creates it directly");
                        continue;
                    }
                    Check(childPopup && controller.SceneObjects.Count == 0, "double-clicking a model with assemblies opens the scene choices");
                    Click(choiceRow);
                    var entry = controller.SceneObjects.Single();
                    bool choseNativeGroup = groupsAvailable && (!layoutAvailable || choiceIndex == 1);
                    Check(entry.Kind == SceneObjectKind.Model && entry.Path == modelPath && driver.Creates.Count == 1 &&
                        (choseNativeGroup ? (entry.ModelParts is [{ Path: nativeGroup }]) : entry.ModelParts!.SequenceEqual(models)),
                        "clicking either scene choice creates one editable scene assembly using its original resources");

                    void Click(Vector2 point)
                    {
                        Frame(point);
                        Frame(point, down: true);
                        Frame(point, down: false);
                    }

                    void Frame(Vector2 point, bool? down = null, bool open = false)
                    {
                        io.AddMousePosEvent(point.X, point.Y);
                        if (down.HasValue) io.AddMouseButtonEvent(0, down.Value);
                        io.DeltaTime = 1f / 60;
                        ImGui.NewFrame();
                        ImGui.Begin("World model QA");
                        if (open) ImGui.OpenPopup("fixture_catalog");
                        if (ImGui.IsPopupOpen("fixture_catalog"))
                        {
                            ImGui.SetNextWindowPos(new(80, 80), ImGuiCond.Always);
                            ImGui.SetNextWindowSize(new(370, 500), ImGuiCond.Always);
                        }
                        if (ImGui.BeginPopup("fixture_catalog"))
                        {
                            var activated = (bool)drawPicker.Invoke(tools, [picker])!;
                            var children = ImGui.GetCurrentContext().CurrentWindow.DC.ChildWindows;
                            if (children.Size != 0)
                                row = children[0].DC.CursorStartPos + new Vector2(45, ImGui.GetTextLineHeight());
                            draw.Invoke(tools, [picker, activated]);
                            var popups = ImGui.GetCurrentContext().OpenPopupStack;
                            if (popups.Size == 2 && popups[1].Window != null)
                            {
                                childPopup = true;
                                var choices = popups[1].Window->DC.ChildWindows;
                                if (choices.Size != 0)
                                    choiceRow = choices[0].DC.CursorStartPos + new Vector2(40,
                                        (choiceIndex + .5f) * ImGui.GetTextLineHeightWithSpacing());
                            }
                            ImGui.EndPopup();
                        }
                        ImGui.End();
                        ImGui.Render();
                    }
                }
                finally { ImGui.DestroyContext(context); }
            }
        }
        finally
        {
            File.Delete(Path.Combine(directory.FullName, "SceneObjectPicker.json"));
            directory.Delete();
        }

        static GamePathEntry FakeItem(GamePathInfo info)
        {
            var entry = (GamePathEntry)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GamePathEntry));
            typeof(GamePathEntry).GetField("<Info>k__BackingField", fields)!.SetValue(entry, info);
            typeof(GamePathEntry).GetField("<DisplayLabel>k__BackingField", fields)!.SetValue(entry, info.DisplayName);
            return entry;
        }
    }

    private static unsafe void VerifyWorldModelPartPointer()
    {
        using var controller = ActorToolkitProbe.Create();
        controller.AttachSceneObjectDriver(new SceneDriver());
        const string path = "bg/ffxiv/test/wall.mdl";
        var part = new SceneModelPart(path, Vector3.Zero, Quaternion.Identity, Vector3.One);
        // Use the existing door-state help branch to keep this pointer test independent of thumbnail resources.
        var door = new SceneModelPart("bg/ffxiv/test/door.sgb", Vector3.UnitZ, Quaternion.Identity, Vector3.One)
            { InitialDoorState = SceneModelDoorState.Open };
        var entry = controller.AddSceneObject(SceneObjectKind.Model, path, displayName: "Wall layout",
            modelParts: [part, part with { Position = Vector3.UnitX }, door])!;
        var state = new DirectorConsoleState();
        var tools = new DirectorSceneObjectTools(controller, new PluginWindow(controller, null!), state);
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var draw = typeof(DirectorSceneObjectTools).GetMethod("DrawEntries", fields)!;
        var expanded = typeof(DirectorSceneObjectTools).GetField("expandedAssembly", fields)!;
        var context = ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(1000, 700);
            io.Fonts.AddFontDefault();
            io.Fonts.Build();
            Vector2 origin = default, secondPart = default;
            float rowHeight = 0;
            Frame(Vector2.Zero);
            Frame(Vector2.Zero);
            Vector2 group = origin + new Vector2(140, rowHeight * 1.5f);
            Click(group);
            Check(expanded.GetValue(tools) == null, "single click selects the group without expanding its parts");
            Click(group);
            Check((string?)expanded.GetValue(tools) == entry.Id, "double-click on a scene group opens its part list");
            Frame(Vector2.Zero);
            Click(secondPart);
            var parts = controller.SceneAssemblyParts(entry);
            bool selected = controller.SelectedScenePart?.Id == parts[1].Id;
            Check(selected && state.ActiveTimelineTrack == TimelineController.ScenePartLane,
                "clicking the second placement of a repeated model selects its own animation lane");
            controller.AddScenePartKey();
            Check(entry.PartTracks is { Count: 1 } && entry.PartTracks.ContainsKey(parts[1].Id),
                "a key placed after pointer selection belongs only to the clicked placement");

            void Click(Vector2 point)
            {
                Frame(point);
                Frame(point, down: true);
                Frame(point, down: false);
            }

            void Frame(Vector2 point, bool? down = null)
            {
                io.AddMousePosEvent(point.X, point.Y);
                if (down.HasValue) io.AddMouseButtonEvent(0, down.Value);
                io.DeltaTime = 1f / 60;
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(new(32, 32), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new(600, 460), ImGuiCond.Always);
                ImGui.Begin("Group parts pointer test", ImGuiWindowFlags.NoTitleBar);
                origin = ImGui.GetCursorScreenPos();
                rowHeight = ImGui.GetTextLineHeightWithSpacing();
                draw.Invoke(tools, [new[] { SceneObjectKind.Model }]);
                var children = ImGui.GetCurrentContext().CurrentWindow.DC.ChildWindows;
                if (children.Size != 0)
                    secondPart = children[0].DC.CursorStartPos + new Vector2(120, rowHeight * 1.5f);
                ImGui.End();
                ImGui.Render();
            }
        }
        finally { ImGui.DestroyContext(context); }
    }

    private static void VerifySceneObjectPickerPreferences()
    {
        var directory = Directory.CreateTempSubdirectory("aaa-object-picker-");
        var log = DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, RootSourceProbe.NullProxy>();
        try
        {
            SceneObjectPickerPreferences.Initialize(directory.FullName, log);
            bool defaults = SceneObjectPickerPreferences.WorldKind == SceneObjectKind.Furniture;
            SceneObjectPickerPreferences.Remember(SceneObjectKind.Model, automaticVfx: false);
            SceneObjectPickerPreferences.Remember(SceneObjectKind.ActorVfx, automaticVfx: false);
            SceneObjectPickerPreferences.Initialize(directory.FullName, log);
            bool modelRestored = SceneObjectPickerPreferences.WorldKind == SceneObjectKind.Model &&
                SceneObjectPickerPreferences.Vfx == (SceneObjectKind.ActorVfx, false);
            SceneObjectPickerPreferences.Remember(SceneObjectKind.Furniture, automaticVfx: false);
            SceneObjectPickerPreferences.Initialize(directory.FullName, log);
            Check(defaults && modelRestored && SceneObjectPickerPreferences.WorldKind == SceneObjectKind.Furniture &&
                SceneObjectPickerPreferences.Vfx == (SceneObjectKind.ActorVfx, false),
                "world model and furniture categories persist across reopening with independent VFX preferences");
            const string model = "bg/ffxiv/test/wall.mdl";
            string furniture = SceneObjectPickerPreferences.FurnitureKey(123);
            SceneObjectPickerPreferences.ToggleFavorite(model);
            SceneObjectPickerPreferences.ToggleFavorite(furniture);
            SceneObjectPickerPreferences.RenameFavorite(model, " 桥边的墙 ");
            SceneObjectPickerPreferences.RenameFavorite(furniture, "工作室椅子");
            SceneObjectPickerPreferences.Initialize(directory.FullName, log);
            Check(SceneObjectPickerPreferences.FavoriteName(model) == "桥边的墙" &&
                SceneObjectPickerPreferences.FavoriteName(furniture) == "工作室椅子",
                "world model and furniture favorite names are saved separately and restored on reopen");
            SceneObjectPickerPreferences.RenameFavorite(furniture, "");
            Check(SceneObjectPickerPreferences.FavoriteName(furniture) == null && SceneObjectPickerPreferences.IsFavorite(furniture),
                "clearing a favorite name keeps the entry pinned with its original name");
        }
        finally
        {
            File.Delete(Path.Combine(directory.FullName, "SceneObjectPicker.json"));
            directory.Delete();
        }
    }

}
