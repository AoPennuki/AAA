using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using TimelineRecorder.Mirror;
using TimelineRecorder.Entities;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class RoomConstructionDisconnectProbe
{
    internal static void Run(string fixture, string directory, bool child, string? guestProbe = null,
        Uri? loopbackRelay = null)
    {
        if (loopbackRelay is { IsLoopback: false }) throw new ArgumentException("The fixture requires a loopback relay.");
        const string layout = "bg/construction-qa/fixture.lvb";
        const string groupName = "访客 · 庭院";
        Directory.CreateDirectory(directory);
        var catalog = TimelineIo.LoadSceneProject(fixture).SceneObjects.Where(e => !e.IsAssembly).ToArray();
        var groupMembers = new[] { catalog[1], catalog[3] };
        var pivot = (groupMembers[0].Initial.Value.Position + groupMembers[1].Initial.Value.Position) / 2;
        var offset = new Vector3(8.5f, 3, -4.25f);
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1.1f);
        var scale = new Vector3(1.25f, .75f, 1.5f);
        var game = new TestGame { ModelsReady = true, SourceX = child ? 16 : 8, SourceYaw = child ? .8f : .4f,
            NetworkFixture = true };
        using var editor = game.CreateEditor();
        game.AttachScene(editor);
        foreach (var item in catalog.Where((_, i) => i % 2 == (child ? 1 : 0)))
        {
            var entry = editor.AddSceneObject(item.Kind, item.Path, displayName: item.Name, modelParts: item.ModelParts)!;
            entry.PartTracks = item.ClonePartTracks();
            entry.Initial = item.Initial.Clone();
        }
        var group = child ? editor.CreateSceneAssembly(
            groupMembers.Select(source => editor.SceneObjects.Single(x => x.Name == source.Name).Id), groupName)! : null;
        string memberName = child ? "QA guest builder" : "QA host builder";
        string peerName = child ? "QA host builder" : "QA guest builder";
        ActorBinding Binding() => new() { GameObjectId = 71, ObjectIndex = 1, Name = memberName };
        var runtime = loopbackRelay == null
            ? TestGame.CreateNetworkRuntime(editor, TestGame.CreateLog(), () => memberName, id => id == 42,
                Binding, hasSceneResource: _ => true)
            : new AaaMirrorRuntime(editor, TestGame.CreateLog(), () => memberName, id => id == 42,
                Binding, hasSceneResource: _ => true, fixtureRelay: loopbackRelay);
        bool ActorReceived() => editor.ActorWorkspaceEntries.SingleOrDefault(actor => actor.DisplayName == peerName) is { } peer &&
            editor.ReadRoomActorFrame(peer) is { } frame && frame.Root.Position.X == (child ? 8 : 16) &&
            frame.Root.Rotation == (child ? .4f : .8f) && frame.Animation.Any(clip => clip.ActionTimelineId == 42);
        Process? guest = null;
        try
        {
            if (child)
            {
                runtime.Join(Console.ReadLine() ?? throw new EndOfStreamException());
                Wait(() => runtime.Snapshot.HasRoom && Complete(editor.SceneObjects) && ActorReceived(), 90);
                var frame = editor.SceneObjectEditorFrame(group!).Clone();
                var transform = frame.Value;
                transform.Position = pivot + offset;
                transform.Rotation = rotation;
                transform.Scale = scale;
                frame.Value = transform;
                editor.UpdateSceneObjectFrame(group!, frame, beginEdit: true);
                Wait(() => GeometryMatches(game, editor.SceneObjects), 60);
                Console.WriteLine("PLACED");
                Console.Out.Flush();
                // Windows Console.In may synchronously block the framework thread even for ReadLineAsync.
                var save = Task.Run(Console.ReadLine);
                Wait(() => save.IsCompleted && GeometryMatches(null, editor.SceneObjectsArchive()), 90);
                if (save.Result != "save") throw new InvalidDataException("Invalid save command");
                editor.SceneProjectPath = Path.Combine(directory, "guest-before-disconnect.gaaa");
                editor.SaveSceneProject();
                Console.WriteLine("SAVED");
                Console.Out.Flush();
                var exit = Task.Run(Console.ReadLine);
                Wait(() => exit.IsCompleted, 90);
                if (exit.Result != "disconnect") throw new InvalidDataException("Invalid test command");
                // Exit only this QA process; no explicit room leave or plugin disposal reaches the relay.
                Environment.Exit(0);
                return;
            }
            runtime.Create();
            Wait(() => runtime.Snapshot.Invitation != null, 45);
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
            foreach (var item in new[] { guestProbe ?? Assembly.GetExecutingAssembly().Location, "--room-builder-child", fixture, directory })
                start.ArgumentList.Add(item);
            if (loopbackRelay != null) start.ArgumentList.Add(loopbackRelay.AbsoluteUri);
            guest = Process.Start(start) ?? throw new IOException("Could not start guest QA process");
            guest.StandardInput.WriteLine(runtime.Snapshot.Invitation);
            var placed = guest.StandardOutput.ReadLineAsync();
            Wait(() => placed.IsCompleted && Complete(editor.SceneObjects) && GeometryMatches(game, editor.SceneObjects) && ActorReceived() &&
                runtime.Snapshot.Roster.Members.Any(m => m.Online && m.Name == "QA guest builder"), 90);
            if (placed.Result != "PLACED") throw new InvalidOperationException("Guest did not finish moving its group");
            guest.StandardInput.WriteLine("save");
            var saved = guest.StandardOutput.ReadLineAsync();
            Wait(() => saved.IsCompleted && GeometryMatches(null, editor.SceneObjectsArchive()), 90);
            if (saved.Result != "SAVED") throw new InvalidOperationException("Guest did not confirm its project file");
            Console.WriteLine("PASS both AAA processes have all nine named original objects, 240 placements and seven part tracks");
            Console.WriteLine("PASS both AAA processes receive the other actor's root, yaw and animation ID");
            guest.StandardInput.WriteLine("disconnect");
            Wait(() => guest.HasExited, 10);
            if (guest.ExitCode != 0) throw new InvalidOperationException("Guest process failed");
            Wait(() => runtime.Snapshot.HasRoom && runtime.Snapshot.Roster.Members.All(m => m.Name != "QA guest builder" || !m.Online), 100);
            if (!Complete(editor.SceneObjects) || !GeometryMatches(game, editor.SceneObjects))
                throw new InvalidDataException("Host lost a placement or its transform after guest transport loss");
            if (loopbackRelay != null)
            {
                Wait(() => runtime.Snapshot.HasRoom &&
                    runtime.Snapshot.Roster.Members.All(m => m.Name != "QA guest builder") &&
                    editor.SceneObjects.Any(row => row.Name == groupName && editor.IsRetainedRoomSceneObject(row)), 100);
                if (!Complete(editor.SceneObjects) || !GeometryMatches(game, editor.SceneObjects))
                    throw new InvalidDataException("The room changed placement geometry on publisher expiry.");
                Console.WriteLine("PASS after the reconnect grace period the host retained the same local assembly and geometry");
            }
            editor.SceneProjectPath = Path.Combine(directory, "host-after-disconnect.gaaa");
            editor.SaveSceneProject();
            var a = OpenFile("host-after-disconnect.gaaa");
            var b = OpenFile("guest-before-disconnect.gaaa");
            if (!Complete(a) || !Complete(b) || a.Where(row => !row.IsAssembly).Any(row => row.SharedPlacementId == null ||
                b.Single(x => x.Name == row.Name).SharedPlacementId != row.SharedPlacementId))
                throw new InvalidDataException("Disk archives disagree after loss of guest connections");
            Console.WriteLine("PASS after the guest process disconnected without leave, the host stayed online and saved the complete build");
            Console.WriteLine("PASS fresh editors opened both disk files with the original placement IDs, names, resources, door states, transforms and part keys");
            Console.WriteLine("PASS both independently reopened rooms place all nine objects at the expected positions, rotations and scales after moving the guest's group");
            if (!b.Any(row => row.IsAssembly && row.Name == groupName) ||
                a.Any(row => row.IsAssembly && row.Name == groupName) != runtime.SharesAssemblyGroups)
                throw new InvalidDataException("Saved group did not match negotiated support");
            if (runtime.SharesAssemblyGroups)
            {
                var hostParent = a.Single(row => row.IsAssembly);
                var guestParent = b.Single(row => row.IsAssembly);
                if (hostParent.SharedPlacementId == null || hostParent.SharedPlacementId != guestParent.SharedPlacementId ||
                    hostParent.AssemblyPivot != pivot || guestParent.AssemblyPivot != pivot ||
                    groupMembers.Any(item => a.Single(x => x.Name == item.Name).ParentAssemblyId != hostParent.Id ||
                        b.Single(x => x.Name == item.Name).ParentAssemblyId != guestParent.Id))
                    throw new InvalidDataException("The two editors lost their common group identity, pivot or members");
                Console.WriteLine("PASS both reopened files retained the same named parent, pivot and two member links");
            }
            runtime.Leave();
            Wait(() => !runtime.Snapshot.Busy && !runtime.Snapshot.HasRoom, 45);
        }
        finally
        {
            if (guest != null)
            {
                if (!guest.HasExited) guest.Kill();
                guest.Dispose();
            }
            runtime.ShutdownOnFramework();
        }

        bool Complete(IReadOnlyList<SceneObjectEntry> rows) => rows.Count(e => !e.IsAssembly) == catalog.Length && catalog.Length == 9 &&
            catalog.Sum(x => x.ModelParts?.Length ?? 0) == 240 && catalog.Sum(x => x.PartTracks?.Count ?? 0) == 7 &&
            catalog.All(source => rows.SingleOrDefault(e => e.Name == source.Name) is { } row && row.Path == source.Path &&
                row.Kind == source.Kind && row.ModelParts.AsSpan().SequenceEqual(source.ModelParts) &&
                TimelineController.SamePartTracks(row.PartTracks, source.PartTracks));

        SceneObjectEntry[] OpenFile(string name)
        {
            var freshGame = new TestGame { ModelsReady = true };
            using var reopened = freshGame.CreateEditor();
            freshGame.AttachScene(reopened);
            reopened.LoadSceneProject(Path.Combine(directory, name), SceneProjectSections.All);
            if (!GeometryMatches(freshGame, reopened.SceneObjects))
                throw new InvalidDataException("Reopened objects are misplaced: " + name);
            return reopened.SceneObjects.Select(x => x.Clone()).ToArray();
        }

        bool GeometryMatches(TestGame? client, IReadOnlyList<SceneObjectEntry> rows)
        {
            foreach (var source in catalog)
            {
                var row = rows.SingleOrDefault(x => x.Name == source.Name);
                if (row == null) return false;
                SceneObjectFrame? output;
                if (client != null)
                {
                    if (!client.SceneFrames.TryGetValue(row.Id, out output)) return false;
                }
                else
                {
                    output = row.Initial.Clone();
                    if (row.ParentAssemblyId is { } parentId)
                    {
                        var parent = rows.SingleOrDefault(entry => entry.Id == parentId);
                        if (parent?.AssemblyPivot is not { } center) return false;
                        TimelineController.ComposeAssemblyFrame(output, parent.Initial, center);
                    }
                }
                var wanted = source.Initial.Value;
                if (groupMembers.Contains(source))
                {
                    wanted.Position = pivot + offset + Vector3.Transform((wanted.Position - pivot) * scale, rotation);
                    wanted.Rotation = Quaternion.Normalize(rotation * wanted.Rotation);
                    wanted.Scale *= scale;
                }
                if (!(Vector3.Distance(wanted.Position, output.Value.Position) <= .001f &&
                    Vector3.Distance(wanted.Scale, output.Value.Scale) <= .001f &&
                    MathF.Abs(Quaternion.Dot(wanted.Rotation, output.Value.Rotation)) >= .99999f)) return false;
            }
            return true;
        }

        void Wait(Func<bool> condition, int seconds)
        {
            var until = Stopwatch.StartNew();
            while (!condition())
            {
                if (guest is { HasExited: true, ExitCode: not 0 } || until.Elapsed.TotalSeconds > seconds)
                    throw new TimeoutException($"Construction QA did not converge ({editor.SceneObjects.Count} rows; {runtime.Snapshot.Status}).");
                runtime.Advance(layout, _ => false);
                Thread.Sleep(12);
            }
        }
    }
}
