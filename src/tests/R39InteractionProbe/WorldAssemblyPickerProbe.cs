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
        Check(arkLayouts.FirstOrDefault() is { Name: "影之国飞艇", IsVerified: true, Parts.Length: 141 } complete &&
            complete.Parts.All(part => data.FileExists(part.Path)),
            "the complete original 141-part Void Ark is the first original-layout choice");
        var gration = catalog.FindAssembliesAsync(WorldModelNames.GrationModel, stop.Token).GetAwaiter().GetResult().Groups;
        Check(gration.FirstOrDefault()?.Path == WorldModelNames.GrationWithEffects &&
            data.FileExists(WorldModelNames.GrationWithEffects),
            "the full Gration map group is the first shared-group choice");

        var deck = catalog.FindAssembliesAsync(WorldModelNames.ArkAirshipDeck, stop.Token).GetAwaiter().GetResult().Layouts;
        Check(deck.FirstOrDefault() is { Name: "影之国飞艇", Parts.Length: 141 } longDeck &&
            longDeck.Parts.Any(part => part.Path == WorldModelNames.ArkAirshipDeck),
            "the Ark long deck selects the full original 141-placement airship");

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
        try
        {
            SceneObjectPickerPreferences.Initialize(directory.FullName, log);
            const string modelPath = "bg/ffxiv/test/wall.mdl";
            const BindingFlags instanceFields = BindingFlags.Instance | BindingFlags.NonPublic;
            foreach (var (hasGroup, hasLayout, preferredKind, preferLayout, expectedMode) in
                new (bool, bool, SceneObjectKind, bool, string?)[]
                {
                    (false, false, SceneObjectKind.Furniture, false, null),
                    (true, true, SceneObjectKind.Model, false, "Single"),
                    (true, true, SceneObjectKind.Furniture, false, "SharedGroup"),
                    (true, true, SceneObjectKind.Model, true, "Layout"),
                    (true, false, SceneObjectKind.Model, true, "Single"),
                    (false, true, SceneObjectKind.Furniture, false, "Single"),
                })
            {
                SceneObjectPickerPreferences.Remember(preferredKind, confirmedModelChoice: true, worldLayout: preferLayout);
                using var controller = ActorToolkitProbe.Create();
                var driver = new SceneDriver();
                controller.AttachSceneObjectDriver(driver);
                var tools = new DirectorSceneObjectTools(controller, new PluginWindow(controller, null!), new DirectorConsoleState());
                var pickerType = typeof(MapWorldModelSelector);
                var picker = (MapWorldModelSelector)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(pickerType);
                var catalog = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WorldModelMapCatalog));
                var map = new WorldModelMapCatalog.Map("bg/ffxiv/test", "test", "Test Map", [], []);
                var groups = new Dictionary<string, WorldModelMapCatalog.NativeGroup[]>();
                if (hasGroup) groups[modelPath] = [new("bg/ffxiv/test/wall.sgb", 2)];
                var layouts = new Dictionary<string, WorldModelMapCatalog.LayoutGroup[]>();
                if (hasLayout)
                {
                    var first = new SceneModelPart(modelPath, Vector3.Zero, Quaternion.Identity, Vector3.One);
                    layouts[modelPath] = [new("Wall layout", "bg/ffxiv/test/level/bg.lgb", [first, first with { Position = Vector3.UnitX }])];
                }
                var references = new WorldModelMapCatalog.References([modelPath], groups, [], layouts);
                var selection = Activator.CreateInstance(pickerType.GetNestedType("Selection", BindingFlags.NonPublic)!,
                    instanceFields | BindingFlags.Public, null, [map, references], null);
                pickerType.GetField("catalog", instanceFields)!.SetValue(picker, catalog);
                pickerType.GetField("selection", instanceFields)!.SetValue(picker, selection);
                pickerType.GetField("preview", instanceFields)!.SetValue(picker, new WorldModelHoverPreview());
                typeof(WorldModelMapCatalog).GetField("owners", instanceFields)!
                    .SetValue(catalog, new ConcurrentDictionary<string, WorldModelMapCatalog.Map?> { [modelPath] = map });
                var item = (GamePathEntry)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GamePathEntry));
                var file = PathIndex.ParsePath(modelPath);
                typeof(GamePathEntry).GetField("<Info>k__BackingField", instanceFields)!.SetValue(item, file);
                typeof(GamePathEntry).GetField("<DisplayLabel>k__BackingField", instanceFields)!.SetValue(item, file.DisplayName);
                typeof(Selector<GamePathEntry>).GetField("_id", instanceFields)!.SetValue(picker, "part_catalog");
                typeof(Selector<GamePathEntry>).GetField("_search", instanceFields)!.SetValue(picker, "");
                typeof(Selector<GamePathEntry>).GetField("_items", instanceFields)!.SetValue(picker, new List<GamePathEntry> { item });
                var pickerUpdates = typeof(Selector<GamePathEntry>).GetField("_taskQueue", instanceFields)!;
                pickerUpdates.SetValue(picker, Task.CompletedTask);
                typeof(Selector<GamePathEntry>).GetField("_filteredAndSortedItems", instanceFields)!.SetValue(picker, new List<GamePathEntry> { item });
                typeof(GamePathSelector).GetField("<MinimumListSize>k__BackingField", instanceFields)!.SetValue(picker, new Vector2(300, 300));
                foreach (string name in new[] { "_selectedExpansions", "_selectedSubtypes", "_selectedAssets" })
                    typeof(WorldObjectSelector).GetField(name, instanceFields)!.SetValue(picker, new HashSet<string>());
                foreach (string name in new[] { "_expansionOptions", "_subtypeOptions", "_assetOptions" })
                    typeof(WorldObjectSelector).GetField(name, instanceFields)!.SetValue(picker, new List<string>());
                var toolsType = typeof(DirectorSceneObjectTools);
                var selectedPath = toolsType.GetField("addScenePath", instanceFields)!;
                var drawPicker = toolsType.GetMethod("DrawPathPicker", instanceFields)!;
                var draw = toolsType.GetMethod("DrawWorldModelLoadChoice", instanceFields)!;
                var context = ImGui.CreateContext();
                try
                {
                    var io = ImGui.GetIO();
                    io.IniFilename = null;
                    io.DisplaySize = new(1000, 700);
                    io.Fonts.AddFontDefault();
                    io.Fonts.Build();
                    bool childPopup = false;
                    Vector2 row = default, confirm = default, cancel = default, firstMode = default;
                    Frame(Vector2.Zero, open: true);
                    Frame(Vector2.Zero);
                    Frame(Vector2.Zero);
                    Click(row);
                    var matches = picker.ModelGroups(modelPath);
                    Check((string?)selectedPath.GetValue(tools) == modelPath && !childPopup && controller.SceneObjects.Count == 0 &&
                        matches.Groups.Length == (hasGroup ? 1 : 0) &&
                        matches.Layers.Length == (hasLayout ? 1 : 0),
                        "single-click on a catalog row selects its path and resolves the correct assembly availability");
                    Click(row);
                    Frame(Vector2.Zero);
                    if (expectedMode == null)
                    {
                        Check(!childPopup && controller.SceneObjects is [{ Kind: SceneObjectKind.Model, Path: modelPath }] &&
                            driver.Creates.Count == 1, "double-click on a standalone world model creates it directly without a modal");
                    }
                    else
                    {
                        var choice = toolsType.GetField("worldModelLoadChoice", instanceFields)!.GetValue(tools);
                        string? actualMode = choice?.GetType().GetProperty("Mode", instanceFields)!.GetValue(choice)?.ToString();
                        Check(childPopup && controller.SceneObjects.Count == 0 && driver.Creates.Count == 0 && actualMode == expectedMode,
                            $"double-click opens group choices before creation and selects {expectedMode} for {preferredKind}/{preferLayout}");
                        if (hasGroup && hasLayout)
                        {
                            var preferenceBefore = (SceneObjectPickerPreferences.WorldModelKind, SceneObjectPickerPreferences.WorldLayout);
                            int changedMode = expectedMode switch { "Single" => 1, "SharedGroup" => 2, _ => 0 };
                            Click(firstMode + Vector2.UnitY * ImGui.GetFrameHeightWithSpacing() * changedMode);
                            Click(cancel);
                            Check(controller.SceneObjects.Count == 0 && toolsType.GetField("worldModelLoadChoice", instanceFields)!.GetValue(tools) == null &&
                                preferenceBefore == (SceneObjectPickerPreferences.WorldModelKind, SceneObjectPickerPreferences.WorldLayout),
                                "clicking Cancel closes the choice without spawning a model or changing preferences");
                            Frame(Vector2.Zero, open: true);
                            Frame(Vector2.Zero);
                            Frame(Vector2.Zero);
                            Click(row);
                            Click(row);
                            Frame(Vector2.Zero);
                            Click(firstMode + Vector2.UnitY * ImGui.GetFrameHeightWithSpacing() * changedMode);
                            Click(confirm);
                            var added = controller.SceneObjects.SingleOrDefault();
                            var confirmedKind = changedMode == 1 ? SceneObjectKind.Furniture : SceneObjectKind.Model;
                            bool confirmedLayout = changedMode == 2;
                            Check(added?.Kind == confirmedKind &&
                                (confirmedLayout ? added?.ModelParts?.Length == 2 : added?.ModelParts == null) &&
                                driver.Creates.Count == 1, $"clicking Load creates exactly one entry in the changed mode {changedMode}");
                            SceneObjectPickerPreferences.Initialize(directory.FullName, log);
                            Check(SceneObjectPickerPreferences.WorldKind == confirmedKind &&
                                SceneObjectPickerPreferences.WorldModelKind == confirmedKind &&
                                SceneObjectPickerPreferences.WorldLayout == confirmedLayout,
                                "confirming the changed radio choice persists its picker and load modes");
                            if (expectedMode == "SharedGroup") VerifyMapSwitchDoesNotLoadPreviousRow();
                        }
                    }

                    void VerifyMapSwitchDoesNotLoadPreviousRow()
                    {
                        Frame(Vector2.Zero, open: true);
                        Frame(Vector2.Zero);
                        Frame(Vector2.Zero);
                        Click(row);
                        var pendingPath = toolsType.GetField("pendingWorldModelPath", instanceFields)!;
                        pendingPath.SetValue(tools, modelPath);
                        int before = controller.SceneObjects.Count;
                        var other = new WorldModelMapCatalog.Map("bg/ffxiv/other", "other", "Other Map", [], []);
                        var empty = new WorldModelMapCatalog.References([], new(), [], new());
                        var newScope = Activator.CreateInstance(pickerType.GetNestedType("Selection", BindingFlags.NonPublic)!,
                            instanceFields | BindingFlags.Public, null, [other, empty], null);
                        SwitchScope(other, newScope);
                        Check(controller.SceneObjects.Count == before && pendingPath.GetValue(tools) == null &&
                            picker.SoftSelected == null && string.IsNullOrEmpty((string?)selectedPath.GetValue(tools)),
                            "switching maps cancels the pending load and clears the previous catalogue selection");

                        selectedPath.SetValue(tools, modelPath);
                        pendingPath.SetValue(tools, modelPath);
                        SwitchScope(map, selection);
                        Check(controller.SceneObjects.Count == before && pendingPath.GetValue(tools) == null &&
                            (string?)selectedPath.GetValue(tools) == modelPath,
                            "switching maps keeps an explicitly entered resource path without reusing its pending load");

                        void SwitchScope(WorldModelMapCatalog.Map target, object? readySelection)
                        {
                            pickerType.GetMethod("SelectMap", instanceFields)!.Invoke(picker, [target]);
                            pickerType.GetField("selection", instanceFields)!.SetValue(picker, readySelection);
                            ((Task)pickerUpdates.GetValue(picker)!).GetAwaiter().GetResult();
                            Frame(Vector2.Zero);
                        }
                    }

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
                            ImGui.SetNextWindowSize(new(325, 470), ImGuiCond.Always);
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
                                Vector2 end = popups[1].Window->DC.CursorPosPrevLine;
                                float cancelWidth = ImGui.CalcTextSize(UiText.T("取消", "Cancel", "キャンセル")).X + ImGui.GetStyle().FramePadding.X * 2;
                                float confirmWidth = ImGui.CalcTextSize(UiText.T("加载", "Load", "読み込む")).X + ImGui.GetStyle().FramePadding.X * 2;
                                float middleY = end.Y + ImGui.GetFrameHeight() * .5f;
                                cancel = new(end.X - cancelWidth * .5f, middleY);
                                confirm = new(end.X - cancelWidth - ImGui.GetStyle().ItemSpacing.X - confirmWidth * .5f, middleY);
                                firstMode = popups[1].Window->DC.CursorStartPos +
                                    new Vector2(8, ImGui.GetTextLineHeightWithSpacing() + ImGui.GetFrameHeight() * .5f);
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
            SceneObjectPickerPreferences.Remember(SceneObjectKind.Furniture, confirmedModelChoice: true);
            SceneObjectPickerPreferences.Initialize(directory.FullName, log);
            Check(SceneObjectPickerPreferences.WorldModelKind == SceneObjectKind.Furniture &&
                !SceneObjectPickerPreferences.WorldLayout, "confirming an original shared group restores its load mode");
            SceneObjectPickerPreferences.Remember(SceneObjectKind.Model);
            SceneObjectPickerPreferences.Initialize(directory.FullName, log);
            Check(SceneObjectPickerPreferences.WorldKind == SceneObjectKind.Model &&
                SceneObjectPickerPreferences.WorldModelKind == SceneObjectKind.Model,
                "choosing the model category after furniture also changes the next group dialog");
            SceneObjectPickerPreferences.Remember(SceneObjectKind.Model, confirmedModelChoice: true, worldLayout: true);
            SceneObjectPickerPreferences.Remember(SceneObjectKind.Furniture);
            SceneObjectPickerPreferences.Initialize(directory.FullName, log);
            Check(SceneObjectPickerPreferences.WorldKind == SceneObjectKind.Furniture &&
                SceneObjectPickerPreferences.WorldModelKind == SceneObjectKind.Model &&
                SceneObjectPickerPreferences.WorldLayout &&
                SceneObjectPickerPreferences.Vfx == (SceneObjectKind.ActorVfx, false),
                "confirmed layouts survive reopening independently of both picker categories");
            SceneObjectPickerPreferences.Remember(SceneObjectKind.Model, confirmedModelChoice: true);
            SceneObjectPickerPreferences.Initialize(directory.FullName, log);
            Check(SceneObjectPickerPreferences.WorldModelKind == SceneObjectKind.Model &&
                !SceneObjectPickerPreferences.WorldLayout, "confirming a single model clears the saved layout choice");
        }
        finally
        {
            File.Delete(Path.Combine(directory.FullName, "SceneObjectPicker.json"));
            directory.Delete();
        }
    }

}
