using System.Numerics;
using Brio.Core;
using Brio.Game.WorldObjects;
using TimelineRecorder.Game;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class SceneAssemblyPartProbe
{
    internal static void Verify()
    {
        using var controller = ActorToolkitProbe.Create();
        var driver = new PreviewDriver();
        controller.AttachSceneObjectDriver(driver);
        const string layoutPath = "bg/ex1/test/wing.mdl";
        var first = new SceneModelPart(layoutPath, new(1, 0, 0), Quaternion.Identity, Vector3.One);
        var second = first with { Position = new(-1, 0, 0) };
        var entry = controller.AddSceneObject(SceneObjectKind.Model, layoutPath,
            displayName: "Wings", modelParts: [first, second])!;
        var parts = controller.SceneAssemblyParts(entry);
        Check(parts.Count == 2 && parts[0].Id != parts[1].Id, "repeated meshes get distinct part tracks");

        controller.SelectScenePart(parts[1]);
        SetOffset(0, Vector3.Zero);
        controller.AddScenePartKey();
        SetOffset(2, Vector3.UnitY * 4);
        controller.AddScenePartKey();
        Check(controller.DirectorDuration >= 2 && controller.SelectedScenePartKeys.Count == 2,
            "part keys extend the director timeline");

        controller.SetDirectorCurrentTime(1, evaluate: true);
        var sample = driver.Parts[parts[1].Id];
        Check(driver.Parts.Count == 1 && sample.Value.Position == Vector3.UnitY * 2,
            "only the selected placement receives the sampled transform");
        var root = new Transform { Position = new(4, 3, 2), Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .5f), Scale = new(2) };
        var actual = WorldModelAssembly.Compose(root, WorldModelAssembly.Offset(second, sample.Value));
        var sibling = WorldModelAssembly.Compose(root, first);
        Check(Vector3.Distance(actual.Position, root.Position + Vector3.Transform(new Vector3(-2, 4, 0), root.Rotation)) < .0001f &&
            Vector3.Distance(sibling.Position, root.Position + Vector3.Transform(Vector3.UnitX * 2, root.Rotation)) < .0001f,
            "part animation composes after the original placement and follows the parent transform");

        string project = Path.GetTempFileName();
        try
        {
            TimelineIo.SaveSceneProject(project, new SceneProjectFile { SceneObjects = [entry] });
            var reloaded = TimelineIo.LoadSceneProject(project).SceneObjects.Single();
            Check(reloaded.ModelParts!.SequenceEqual([first, second]) && reloaded.PartTracks!.Keys.SequenceEqual([parts[1].Id]) &&
                reloaded.PartTracks[parts[1].Id].Select(key => key.Time).SequenceEqual([0f, 2f]), "part animation survives project reload");
        }
        finally { File.Delete(project); }

        string key = TimelineController.SceneKeyToken(entry.Id, TimelineController.ScenePartLane, controller.SelectedScenePartKeys[1].Id);
        Check(controller.CopyTimelineKeyframes([key]) && controller.PasteTimelineKeyframesAt(3, targetSceneObjectId: entry.Id) &&
            controller.SelectedScenePartKeys.Any(frame => frame.Time == 3), "clipboard preserves the part binding");
        controller.ClearSelectedScenePartTrack();
        Check(driver.Parts.Count == 0 && controller.SelectedScenePartKeys.Count == 0, "clearing the track restores the authored part transform");
        controller.UndoTimelineEdit();
        Check(controller.SelectedScenePartKeys.Count == 3 && driver.Parts.ContainsKey(parts[1].Id),
            "undo restores the part track and preview");
        VerifyDoorStateArchive();
        VerifyCustomAssembly();
        VerifyReplacingAuthoredLayout();
        VerifyBatchedCreation();

        void SetOffset(float time, Vector3 offset)
        {
            controller.SetDirectorCurrentTime(time, evaluate: true);
            var frame = controller.ScenePartEditorFrame().Clone();
            var value = frame.Value;
            value.Position = offset;
            frame.Value = value;
            controller.PreviewScenePart(frame);
        }
    }

    private static void VerifyBatchedCreation()
    {
        const string path = "bg/test/placed-wall.mdl";
        var placements = Enumerable.Range(0, 58).Select(i =>
            new SceneModelPart(path, new(i, 0, 0), Quaternion.Identity, Vector3.One)).ToArray();
        var created = new List<ProbeWorldObject>();
        var observed = new List<nint>();
        using var group = new WorldModelAssembly(path, placements, Transform.Identity) { IsVisible = true };
        using var second = new WorldModelAssembly(path, placements, Transform.Identity);
        int parts = 24;
        long ticks = long.MaxValue;
        group.CreateBatch(ref parts, ref ticks, CreatePart, observed.Add);
        second.CreateBatch(ref parts, ref ticks, CreatePart, observed.Add);
        Check(group.CreatedParts == 24 && second.CreatedParts == 0 && observed.Count == 24 &&
            created.All(part => !part.IsVisible) && group.GetParts().Count == 58,
            "large layout queues one shared frame budget and exposes stable authored bindings");

        var root = new Transform { Position = Vector3.One * 10, Rotation = Quaternion.Identity, Scale = Vector3.One };
        var animated = group.GetParts()[30];
        var pending = new SceneObjectFrame
        {
            Value = new() { Position = Vector3.UnitY * 3, Rotation = Quaternion.Identity, Scale = Vector3.One },
        };
        group.SetTransform(root);
        group.ApplyParts(new Dictionary<string, SceneObjectFrame> { [animated.Id] = pending });
        Advance(group);
        Check(created.All(part => !part.IsVisible), "pending layout stays hidden until all parts exist");
        Advance(group);
        Check(group.IsComplete && observed.Count == 58 && created.All(part => part.IsVisible) &&
            created[30].GetTransform().Position == root.Position + placements[30].Position + pending.Value.Position &&
            created[31].GetTransform().Position == root.Position + placements[31].Position,
            "completed layout applies the latest parent, part and visible state before reveal");

        int prior = created.Count;
        Advance(second);
        second.Dispose();
        Advance(second);
        Check(created.Count == prior + 24 && created.Skip(prior).All(part => part.Disposed == 1),
            "cancelled layout releases each pending placement and schedules no later allocations");

        using var failed = new WorldModelAssembly(path, placements, Transform.Identity) { IsVisible = true };
        prior = created.Count;
        parts = 24;
        ticks = long.MaxValue;
        bool rejected = false;
        try
        {
            failed.CreateBatch(ref parts, ref ticks, CreatePart, address =>
            {
                observed.Add(address);
                if (failed.CreatedParts == 9) throw new InvalidOperationException("native registration failed");
            });
        }
        catch (InvalidOperationException) { rejected = true; }
        failed.Dispose();
        Check(rejected && failed.CreatedParts == 0 && created.Count == prior + 9 &&
            created.Skip(prior).All(part => part.Disposed == 1 && !part.IsVisible),
            "failed layout releases all allocated placements without revealing a partial group");

        void Advance(WorldModelAssembly layout)
        {
            parts = 24;
            ticks = long.MaxValue;
            layout.CreateBatch(ref parts, ref ticks, CreatePart, observed.Add);
        }

        WorldObject CreatePart(SceneModelPart _, Transform transform)
        {
            var part = new ProbeWorldObject(created.Count + 1);
            part.SetTransform(transform);
            created.Add(part);
            return part;
        }
    }

    private sealed class ProbeWorldObject(nint address) : WorldObject
    {
        public override WorldObjectType ObjectType => WorldObjectType.BgObject;
        public override nint Address => Disposed == 0 ? address : 0;
        internal int Disposed { get; private set; }
        public override Transform GetTransform() => Transform;
        public override void SetTransform(Transform value) => Transform = value;
        public override void Destroy() => Disposed++;
        public override void Dispose() => Destroy();
    }

    private static void VerifyDoorStateArchive()
    {
        var frame = new SceneModelPart("bg/test/door.mdl", Vector3.Zero, Quaternion.Identity, Vector3.One);
        var door = new SceneModelPart("bg/test/door.sgb", Vector3.Zero, Quaternion.Identity, Vector3.One);
        var entry = new SceneObjectEntry { Kind = SceneObjectKind.Model, Path = frame.Path, ModelParts =
            [frame, door with { InitialDoorState = SceneModelDoorState.Open }, door with { InitialDoorState = SceneModelDoorState.Closed }] };
        string project = Path.GetTempFileName();
        try
        {
            TimelineIo.SaveSceneProject(project, new SceneProjectFile { SceneObjects = [entry] });
            var parts = TimelineIo.LoadSceneProject(project).SceneObjects.Single().ModelParts!;
            Check(parts.SequenceEqual(entry.ModelParts!) && parts[0].InitialDoorState == SceneModelDoorState.Automatic,
                "original door variants and legacy defaults survive project reload");
            var edited = WorldModelAssembly.Offset(parts[1], new() { Position = Vector3.UnitX, Rotation = Quaternion.Identity, Scale = Vector3.One });
            Check(edited.InitialDoorState == SceneModelDoorState.Open,
                "editing a door placement keeps its original state");
        }
        finally { File.Delete(project); }
    }

    private static void VerifyCustomAssembly()
    {
        using var controller = ActorToolkitProbe.Create();
        var driver = new PreviewDriver();
        controller.AttachSceneObjectDriver(driver);
        var mountain = controller.AddSceneObject(SceneObjectKind.Model, "bg/test/mountain.mdl", displayName: "Mountain")!;
        var house = controller.AddSceneObject(SceneObjectKind.Furniture, "bg/test/house.sgb", displayName: "House")!;
        SetFrame(mountain, new(-4, 0, 0));
        controller.SelectSceneObject(house.Id);
        SetFrame(house, new(4, 0, 0));
        controller.AddSceneObjectKey(house.Id);
        controller.SetDirectorCurrentTime(2, evaluate: true);
        SetFrame(house, new(4, 0, 2));
        controller.AddSceneObjectKey(house.Id);
        controller.SetDirectorCurrentTime(0, evaluate: true);
        var group = controller.CreateSceneAssembly([mountain.Id, house.Id], "Mountain and house")!;
        Check(group.IsAssembly && group.AssemblyPivot == Vector3.Zero && driver.CreateCount == 2 &&
            controller.SceneAssemblyMembers(group.Id).Count == 2, "custom grouping keeps both existing scene instances");
        controller.AddSceneObjectKey(group.Id);
        controller.SetDirectorCurrentTime(2, evaluate: true);
        SetFrame(group, new(10, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2), new Vector3(2));
        controller.AddSceneObjectKey(group.Id);
        Check(Near(driver.Frames[mountain.Id].Value.Position, new(10, -8, 0)) &&
            Near(driver.Frames[house.Id].Value.Position, new(10, 8, 4)) && house.Keys.Count == 2,
            "parent keys combine mixed model kinds while preserving child animation");

        controller.SetSceneObjectEnabled(group.Id, false);
        Check(!driver.Frames[mountain.Id].Visible && !driver.Frames[house.Id].Visible && mountain.Enabled && house.Enabled,
            "parent visibility applies to every member while preserving child settings");
        controller.SetSceneObjectEnabled(group.Id, true);
        Check(controller.ReadSceneObject(house.Id) && Near(house.Keys.Last().Value.Position, new(4, 0, 2)),
            "reading a grouped instance converts the displayed value back to its authored coordinates");
        controller.SelectSceneObject(group.Id);
        string archive = Path.GetTempFileName();
        try
        {
            TimelineIo.SaveSceneProject(archive, new SceneProjectFile { SceneObjects = controller.SceneObjectsArchive() });
            var saved = TimelineIo.LoadSceneProject(archive).SceneObjects;
            Check(saved.Single(item => item.IsAssembly).AssemblyPivot == Vector3.Zero &&
                saved.Count(item => item.ParentAssemblyId == group.Id) == 2, "custom grouping survives project reload");
            controller.ImportSceneObjects(saved);
            var copy = controller.SceneObjects.Single(item => item.IsAssembly && item.Id != group.Id);
            Check(controller.SceneAssemblyMembers(copy.Id).Count == 2 &&
                controller.SceneAssemblyMembers(group.Id).Count == 2, "archive import remaps the parent and member links");
            controller.UndoTimelineEdit();
        }
        finally { File.Delete(archive); }

        controller.RemoveSceneObject(group.Id);
        Check(controller.SceneObjects.Count == 2 && controller.SceneObjects.All(item => item.ParentAssemblyId == null) &&
            Near(driver.Frames[mountain.Id].Value.Position, new(10, -8, 0)) && Near(driver.Frames[house.Id].Value.Position, new(10, 8, 4)),
            "ungrouping leaves both members in place at the current playhead");
        controller.UndoTimelineEdit();
        Check(controller.SceneAssemblyMembers(group.Id).Count == 2, "undo restores the custom assembly");

        void SetFrame(SceneObjectEntry entry, Vector3 p, Quaternion? rotation = null, Vector3? scale = null)
        {
            var frame = controller.SceneObjectEditorFrame(entry).Clone();
            var value = frame.Value;
            value.Position = p;
            value.Rotation = rotation ?? Quaternion.Identity;
            value.Scale = scale ?? Vector3.One;
            frame.Value = value;
            controller.UpdateSceneObjectFrame(entry, frame, beginEdit: true);
        }

        static bool Near(Vector3 a, Vector3 b) => Vector3.DistanceSquared(a, b) < .000001f;
    }

    private static void VerifyReplacingAuthoredLayout()
    {
        using var controller = ActorToolkitProbe.Create();
        var driver = new PreviewDriver();
        controller.AttachSceneObjectDriver(driver);
        const string path = "bg/test/wall.mdl";
        var part = new SceneModelPart(path, Vector3.Zero, Quaternion.Identity, Vector3.One);
        var original = controller.AddSceneObject(SceneObjectKind.Model, path, modelParts: [part])!;
        var other = controller.AddSceneObject(SceneObjectKind.PointLight, "")!;
        string project = Path.GetTempFileName();
        try
        {
            var replacement = original.Clone();
            replacement.ModelParts = [part with { Position = Vector3.UnitX }, part];
            TimelineIo.SaveSceneProject(project, new SceneProjectFile { SceneObjects = [replacement] });

            controller.LoadSceneProject(project, SceneProjectSections.Objects);
            Check(driver.Creates.GetValueOrDefault(original.Id) == 2 &&
                driver.Layouts[original.Id]!.SequenceEqual(replacement.ModelParts) &&
                driver.Creates.GetValueOrDefault(other.Id) == 1,
                "loading changed placements under the same resource and ID recreates only the changed group");

            controller.LoadSceneProject(project, SceneProjectSections.Objects);
            Check(driver.Creates.GetValueOrDefault(original.Id) == 2,
                "loading the same placements keeps the current group");
        }
        finally { File.Delete(project); }
    }

    private static void Check(bool ok, string message)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} scene assembly part: {message}");
        if (!ok) Environment.ExitCode = 1;
    }

    private sealed class PreviewDriver : ISceneObjectDriver
    {
        private readonly HashSet<string> instances = [];
        internal IReadOnlyDictionary<string, SceneObjectFrame> Parts { get; private set; } =
            new Dictionary<string, SceneObjectFrame>();
        internal Dictionary<string, SceneObjectFrame> Frames { get; } = new();
        internal Dictionary<string, int> Creates { get; } = new();
        internal Dictionary<string, SceneModelPart[]?> Layouts { get; } = new();
        internal int CreateCount { get; private set; }
        public string Status => "";
        public bool IsAvailable => true;
        public Vector3? Anchor => Vector3.Zero;
        public bool Contains(string id) => instances.Contains(id);
        public SceneObjectCreateResult Create(SceneObjectEntry entry, ActorBinding? caster = null, ActorBinding? target = null)
        {
            instances.Add(entry.Id);
            CreateCount++;
            Creates[entry.Id] = Creates.GetValueOrDefault(entry.Id) + 1;
            Layouts[entry.Id] = entry.ModelParts;
            return SceneObjectCreateResult.Started;
        }
        public bool TryApply(string id, SceneObjectFrame frame)
        {
            if (!Contains(id)) return false;
            Frames[id] = frame.Clone();
            return true;
        }
        public void ApplyParts(string id, IReadOnlyDictionary<string, SceneObjectFrame> frames)
        {
            if (Contains(id)) Parts = frames;
        }
        public bool TryRead(string id, out SceneObjectFrame frame)
        {
            frame = Frames.TryGetValue(id, out var selected) ? selected.Clone() : new();
            return Frames.ContainsKey(id);
        }
        public void Remove(string id) { instances.Remove(id); Frames.Remove(id); }
        public void Clear() { instances.Clear(); Frames.Clear(); }
        public void Dispose() => Clear();
        public void SetPaused(bool paused) { }
        public void Update() { }
    }
}
