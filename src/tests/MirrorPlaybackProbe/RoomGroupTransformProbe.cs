using System.Diagnostics;
using System.Numerics;
using TimelineRecorder.Mirror;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class RoomGroupTransformProbe
{
    private sealed record Pose(Vector3 Position, Quaternion Rotation, Vector3 Scale)
    {
        internal static Pose At(float x, float y, float z) => new(new(x, y, z), Quaternion.Identity, Vector3.One);

        internal Pose InWorld(Pose parent, Vector3 pivot) => new(
            parent.Position + Vector3.Transform((Position - pivot) * parent.Scale, parent.Rotation),
            Quaternion.Normalize(parent.Rotation * Rotation), parent.Scale * Scale);

        internal bool Matches(SceneObjectFrame? frame) => frame != null &&
            Vector3.Distance(Position, frame.Value.Position) < .001f && Vector3.Distance(Scale, frame.Value.Scale) < .001f &&
            MathF.Abs(Quaternion.Dot(Rotation, frame.Value.Rotation)) > .99999f;
    }

    internal static void Run(string fixture, string directory)
    {
        Directory.CreateDirectory(directory);
        var sources = TimelineIo.LoadSceneProject(fixture).SceneObjects;
        var gate = sources.Single(x => x.ModelParts?.Length == 4 && x.Name == "格里达尼亚白狼门");
        var moon = sources.Single(x => x.Name == "影之国巨月");
        var aGame = new TestGame { ModelsReady = true };
        var bGame = new TestGame { ModelsReady = true };
        using var aEditor = aGame.CreateEditor();
        using var bEditor = bGame.CreateEditor();
        aGame.AttachScene(aEditor);
        bGame.AttachScene(bEditor);
        var door = bEditor.AddSceneObject(gate.Kind, gate.Path, displayName: gate.Name, modelParts: gate.ModelParts)!;
        var lamp = bEditor.AddSceneObject(moon.Kind, moon.Path, displayName: moon.Name)!;
        var doorLocal = Pose.At(2, 1, -3);
        var lampLocal = Pose.At(-3, 2, 4);
        Edit(bEditor, door, doorLocal);
        Edit(bEditor, lamp, lampLocal);
        var house = bEditor.CreateSceneAssembly([door.Id, lamp.Id], "合建 · 门庭")!;
        var pivot = (doorLocal.Position + lampLocal.Position) / 2;
        var root = new Pose(pivot + new Vector3(7, 3, -4), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), new(1.5f, 2, .75f));
        var a = TestGame.CreateNetworkRuntime(aEditor, TestGame.CreateLog(), () => "Placement A", hasSceneResource: _ => true);
        var b = TestGame.CreateNetworkRuntime(bEditor, TestGame.CreateLog(), () => "Placement B", hasSceneResource: _ => true);
        try
        {
            a.Create();
            Wait(() => a.Snapshot.Invitation != null, "host opens room");
            b.Join(a.Snapshot.Invitation!);
            Wait(() => b.Snapshot.HasRoom && aEditor.SceneObjects.Any(x => x.Name == lamp.Name) &&
                aEditor.SceneObjects.Any(x => x.Name == door.Name && x.ModelParts?.Length == 4), "both original placements arrived");
            bool groups = a.SharesAssemblyGroups;
            Console.WriteLine($"NEGOTIATED sceneAssemblies={groups}");
            var remoteDoor = aEditor.SceneObjects.Single(x => x.Name == door.Name);
            var remoteLamp = aEditor.SceneObjects.Single(x => x.Name == lamp.Name);
            Edit(bEditor, house, root);
            CheckBoth("parent translation, quarter-turn and nonuniform scale", doorLocal, lampLocal);
            CheckFiles("transformed");

            doorLocal = new(new(4, 2, -1), Quaternion.CreateFromAxisAngle(Vector3.UnitX, .4f), new(.8f, 1.25f, .6f));
            Edit(aEditor, remoteDoor, groups ? doorLocal : doorLocal.InWorld(root, pivot));
            CheckBoth("other builder adjusts one member", doorLocal, lampLocal);

            root = new(pivot + new Vector3(-3, 5, 8), Quaternion.CreateFromAxisAngle(Vector3.UnitY, -.65f), new(.75f, 1.5f, 2));
            Edit(bEditor, house, root);
            CheckBoth("moving the group again preserves the other builder's child edit", doorLocal, lampLocal);
            lampLocal = new(new(-6, 2, 7), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -.3f), new(1.2f, .8f, 1));
            Edit(bEditor, lamp, lampLocal);
            CheckBoth("owner edits one member in its parent space", doorLocal, lampLocal);
            for (int step = 1; step <= 18; step++)
            {
                root = new(pivot + new Vector3(step * .3f, step * .15f, -step * .2f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, step * .1f), new(1 + step * .04f, 1, 2 - step * .025f));
                Edit(bEditor, house, root);
                a.Advance("assembly-world.lvb", _ => false);
                b.Advance("assembly-world.lvb", _ => false);
                Thread.Sleep(45);
            }
            CheckBoth("a continuous drag leaves every member at the final transform", doorLocal, lampLocal);
            var expanded = root;
            root = root with { Scale = new(0, 1, 2) };
            Edit(bEditor, house, root);
            CheckBoth("a collapsed group keeps finite transforms", doorLocal, lampLocal);
            root = expanded;
            Edit(bEditor, house, root);
            CheckBoth("restoring parent scale also restores the child positions", doorLocal, lampLocal);
            CheckFiles("online");
            b.Leave();
            Wait(() => !b.Snapshot.HasRoom && !b.Snapshot.Busy && a.Snapshot.HasRoom &&
                a.Snapshot.Roster.Members.All(x => x.Name != "Placement B" || !x.Online), "guest leaves while host remains online");
            CheckFiles("guest-offline");
            a.Leave();
            Wait(() => !a.Snapshot.HasRoom && !a.Snapshot.Busy, "host closes room");
            CheckFiles("closed");

            void CheckBoth(string label, Pose localDoor, Pose localLamp)
            {
                var worldDoor = localDoor.InWorld(root, pivot);
                var worldLamp = localLamp.InWorld(root, pivot);
                bool Correct() => worldDoor.Matches(aGame.SceneFrames.GetValueOrDefault(remoteDoor.Id)) &&
                    worldDoor.Matches(bGame.SceneFrames.GetValueOrDefault(door.Id)) &&
                    worldLamp.Matches(aGame.SceneFrames.GetValueOrDefault(remoteLamp.Id)) &&
                    worldLamp.Matches(bGame.SceneFrames.GetValueOrDefault(lamp.Id));
                Wait(Correct, label, stable: true, detail: () =>
                    $"expected door={worldDoor.Position}, host={aGame.SceneFrames.GetValueOrDefault(remoteDoor.Id)?.Value.Position}, guest={bGame.SceneFrames.GetValueOrDefault(door.Id)?.Value.Position}, expected lamp={worldLamp.Position}, host={aGame.SceneFrames.GetValueOrDefault(remoteLamp.Id)?.Value.Position}, guest={bGame.SceneFrames.GetValueOrDefault(lamp.Id)?.Value.Position}");
            }

            void CheckFiles(string stage)
            {
                foreach (var (owner, editor) in new[] { ("host", aEditor), ("guest", bEditor) })
                {
                    editor.SceneProjectPath = Path.Combine(directory, $"{stage}-{owner}.gaaa");
                    editor.SaveSceneProject();
                    var fresh = new TestGame { ModelsReady = true };
                    using var opened = fresh.CreateEditor();
                    fresh.AttachScene(opened);
                    opened.LoadSceneProject(editor.SceneProjectPath, SceneProjectSections.All);
                    foreach (var (item, pose) in new[] { (door, doorLocal), (lamp, lampLocal) })
                    {
                        var row = opened.SceneObjects.Single(x => x.SharedPlacementId == item.SharedPlacementId);
                        if (!pose.InWorld(root, pivot).Matches(fresh.SceneFrames.GetValueOrDefault(row.Id)))
                            throw new InvalidDataException($"{stage}-{owner}: reopened {item.Name} has transform {fresh.SceneFrames.GetValueOrDefault(row.Id)?.Value.Position}, expected {pose.InWorld(root, pivot).Position}");
                    }
                }
                Console.WriteLine($"PASS {stage} both independently reopened projects render the same two world transforms");
            }
        }
        finally { b.ShutdownOnFramework(); a.ShutdownOnFramework(); }

        void Wait(Func<bool> done, string label, bool stable = false, Func<string>? detail = null)
        {
            var elapsed = Stopwatch.StartNew();
            long? since = null;
            while (elapsed.Elapsed.TotalSeconds < 24)
            {
                a.Advance("assembly-world.lvb", _ => false);
                b.Advance("assembly-world.lvb", _ => false);
                if (done())
                {
                    since ??= elapsed.ElapsedMilliseconds;
                    if (!stable || elapsed.ElapsedMilliseconds - since >= 650) { Console.WriteLine("PASS " + label); return; }
                }
                else since = null;
                Thread.Sleep(12);
            }
            throw new TimeoutException(label + " " + detail?.Invoke());
        }
    }

    private static void Edit(TimelineController editor, SceneObjectEntry row, Pose pose)
    {
        editor.SelectSceneObject(row.Id);
        var frame = editor.SceneObjectEditorFrame(row).Clone();
        var value = frame.Value;
        value.Position = pose.Position;
        value.Rotation = pose.Rotation;
        value.Scale = pose.Scale;
        frame.Value = value;
        editor.UpdateSceneObjectFrame(row, frame, beginEdit: true);
    }
}
