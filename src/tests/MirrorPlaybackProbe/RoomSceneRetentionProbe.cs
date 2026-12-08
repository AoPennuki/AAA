using System.Numerics;
using TimelineRecorder.Mirror;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class RoomSceneRetentionProbe
{
    internal static void Run(Uri relay, string? archiveDirectory = null)
    {
        if (!relay.IsLoopback) throw new ArgumentException("Use an isolated loopback relay with PublisherGraceSeconds=1.");
        const string layout = "house-fixture.lvb";
        var hostGame = new TestGame { ModelsReady = true };
        var guestGame = new TestGame { ModelsReady = true };
        var newcomerGame = new TestGame { ModelsReady = true };
        using var hostEditor = hostGame.CreateEditor();
        using var guestEditor = guestGame.CreateEditor();
        using var newcomerEditor = newcomerGame.CreateEditor();
        hostGame.AttachScene(hostEditor);
        guestGame.AttachScene(guestEditor);
        newcomerGame.AttachScene(newcomerEditor);
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", relay.AbsoluteUri);
        var host = TestGame.CreateNetworkRuntime(hostEditor, TestGame.CreateLog(), hasSceneResource: _ => true);
        var newcomer = TestGame.CreateNetworkRuntime(newcomerEditor, TestGame.CreateLog(), () => "Late builder", hasSceneResource: _ => true);
        using var proxy = new NetworkDropProxy(relay);
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", proxy.Endpoint.AbsoluteUri);
        var guest = TestGame.CreateNetworkRuntime(guestEditor, TestGame.CreateLog(), () => "Guest builder", hasSceneResource: _ => true);
        const string wall = "Fixture wall", door = "Fixture door", trim = "Hidden fixture trim";
        var originalWall = Add(hostEditor, wall, 4);
        var originalDoor = Add(guestEditor, door, 7);
        var originalTrim = Add(guestEditor, trim, 9);
        const int panels = 276;
        for (int i = 0; i < panels; i++) Add(hostEditor, $"Fixture panel {i}", i + 50);
        originalDoor.FurnitureGroupId = originalTrim.FurnitureGroupId = Guid.NewGuid().ToString("N");
        guestEditor.SetSceneObjectEnabled(originalTrim.Id, false);

        try
        {
            if (archiveDirectory != null) Directory.CreateDirectory(archiveDirectory);
            host.Create();
            Until(() => host.Snapshot.Invitation != null, "host opens the construction room");
            string code = host.Snapshot.Invitation!;
            Until(() => host.Snapshot.SharedObjects?.Count(entry => entry.Published) == panels + 1,
                "server accepts and confirms a room containing more than 273 placed objects");
            guest.Join(code);
            Until(() => At(guestGame, Find(guestEditor, wall), 4) && At(hostGame, Find(hostEditor, door), 7) &&
                Find(hostEditor, trim) is { Enabled: false } &&
                guestEditor.SceneObjects.Count(entry => entry.Name.StartsWith("Fixture panel ", StringComparison.Ordinal)) == panels,
                "late snapshot contains the entire room and both peers receive the other's placements");
            var remoteWall = Find(guestEditor, wall)!;
            var remoteDoor = Find(hostEditor, door)!;
            Move(guestEditor, remoteWall, 12);
            Move(hostEditor, remoteDoor, 21);
            Until(() => At(hostGame, originalWall, 12) && At(guestGame, remoteWall, 12) &&
                At(hostGame, remoteDoor, 21) && At(guestGame, originalDoor, 21),
                "confirmed edits converge on both versions of the house");
            var remoteTrim = Find(hostEditor, trim)!;
            Check(remoteDoor.FurnitureGroupId == remoteTrim.FurnitureGroupId && remoteDoor.FurnitureGroupId != null,
                "both furniture members retain the same original group");
            SaveBoth("online", 12, 21);

            // Freeze bytes at the guest's TCP proxy. The inspector gets a draft
            // but the relay and the host only know the previously agreed position.
            proxy.HoldClientWrites(true);
            Move(guestEditor, remoteWall, 99);
            Move(guestEditor, originalDoor, 66);
            Check(guestEditor.SceneObjectEditorFrame(remoteWall).Value.Position.X == 99 &&
                guestEditor.SceneObjectEditorFrame(originalDoor).Value.Position.X == 66,
                "unsent edits to either builder's object are visible only in the interrupted guest's draft");
            SaveBoth("unconfirmed", 12, 21);
            proxy.Disconnect();
            proxy.HoldClientWrites(false);
            Until(() => !guest.Snapshot.HasRoom && !guest.Snapshot.Busy &&
                host.Snapshot.Roster.Members.All(member => member.Name != "Guest builder"),
                "guest connection expires beyond the relay resume window");
            Check(At(hostGame, remoteDoor, 21) && At(guestGame, originalDoor, 21) &&
                At(hostGame, originalWall, 12) && At(guestGame, remoteWall, 12) &&
                hostEditor.SceneObjects.Contains(remoteTrim) && !remoteTrim.Enabled && guestEditor.SceneObjects.Contains(originalTrim),
                "both clients retain the last confirmed geometry and disabled furniture after terminal disconnect");
            SaveBoth("offline", 12, 21);

            newcomer.Join(code);
            Until(() => At(newcomerGame, Find(newcomerEditor, wall), 12) && At(newcomerGame, Find(newcomerEditor, door), 21) &&
                Find(newcomerEditor, trim) is { Enabled: false } &&
                newcomerEditor.SceneObjects.Count(entry => entry.Name.StartsWith("Fixture panel ", StringComparison.Ordinal)) == panels,
                "late join downloads the departed builder's furniture from the relay");
            var newDoor = Find(newcomerEditor, door)!;
            Check(newDoor.Id == remoteDoor.Id && newcomerEditor.SceneObjects.Count(entry => entry.Name == door) == 1,
                "confirmed furniture identity survives source expiry");
            Move(newcomerEditor, newDoor, 22);
            Until(() => At(hostGame, remoteDoor, 22) && At(newcomerGame, newDoor, 22),
                "remaining participants can keep building while the original builder is offline");
            guest.Join(code);
            Until(() => guest.Snapshot.HasRoom && guest.Snapshot.SharedObjects?.Any(entry => entry.Name == door) == true &&
                At(guestGame, originalDoor, 22), "returning builder reuses the original local furniture and downloads the offline edit");
            Move(guestEditor, originalDoor, 23);
            Until(() => At(hostGame, remoteDoor, 23) && At(newcomerGame, newDoor, 23) && At(guestGame, originalDoor, 23),
                "all active clients edit the same object after rejoining");
            Check(guestEditor.SceneObjects.Count(entry => entry.Name == door) == 1 &&
                hostEditor.SceneObjects.Count(entry => entry.Name == door) == 1,
                "rejoining creates no extra copy of the shared door");
            host.Leave();
            Until(() => !host.Snapshot.HasRoom && !guest.Snapshot.HasRoom && !newcomer.Snapshot.HasRoom,
                "host closes the room");
            Check(At(hostGame, remoteDoor, 23) && At(guestGame, originalDoor, 23) &&
                At(newcomerGame, newDoor, 23) && hostEditor.SceneObjects.Contains(remoteTrim),
                "closing the room leaves each editor with the same final confirmed placements");
            Check(Archive(hostEditor).SequenceEqual(Archive(guestEditor)) &&
                Archive(hostEditor).SequenceEqual(Archive(newcomerEditor)),
                "all three editors would save the same furniture, groups and confirmed transforms");
            SaveBoth("closed", 12, 23);
            if (archiveDirectory != null)
            {
                newcomer.Create();
                Until(() => newcomer.Snapshot.SharedObjects?.Count(entry => entry.Published) == panels + 3,
                    "a former observer starts a new room with the entire retained house");
                ReopenSavedHouse(archiveDirectory, relay, newcomer, newcomerEditor, newcomerGame, layout, panels + 3);
            }
        }
        finally { newcomer.ShutdownOnFramework(); guest.ShutdownOnFramework(); host.ShutdownOnFramework(); }

        void SaveBoth(string stage, float wallX, float doorX)
        {
            if (archiveDirectory == null) return;
            var first = SaveAndLoad(hostEditor, Path.Combine(archiveDirectory, stage + "-host.gaaa"));
            var second = SaveAndLoad(guestEditor, Path.Combine(archiveDirectory, stage + "-guest.gaaa"));
            foreach (var project in new[] { first, second })
            {
                Check(project.SceneObjects.Count == panels + 3 &&
                    project.SceneObjects.Single(item => item.Name == wall).Initial.Value.Position.X == wallX &&
                    project.SceneObjects.Single(item => item.Name == door).Initial.Value.Position.X == doorX &&
                    !project.SceneObjects.Single(item => item.Name == trim).Enabled,
                    $"{stage} {project.ProjectName} disk save has all {panels + 3} confirmed placements with expected transforms");
            }
            Check(SavedPlacements(first).SequenceEqual(SavedPlacements(second)),
                $"{stage} .gaaa files agree by shared object identity, resource, name, group, visibility and transform");
        }

        void Until(Func<bool> predicate, string label)
        {
            long deadline = Environment.TickCount64 + 16_000;
            while (!predicate())
            {
                host.Advance(layout, _ => false);
                guest.Advance(layout, _ => false);
                newcomer.Advance(layout, _ => false);
                if (Environment.TickCount64 >= deadline)
                    throw new InvalidOperationException($"{label} timed out. {host.Snapshot.Status} / {guest.Snapshot.Status} / {newcomer.Snapshot.Status}");
                Thread.Sleep(10);
            }
            Check(true, label);
        }
    }

    private static SceneProjectFile SaveAndLoad(TimelineController editor, string path)
    {
        editor.SceneProjectPath = path;
        editor.SaveSceneProject();
        return TimelineIo.LoadSceneProject(path);
    }

    private static IEnumerable<(Guid Id, string Name, string Path, string? Group, bool Enabled, Vector3 Position, Quaternion Rotation, Vector3 Scale)>
        SavedPlacements(SceneProjectFile project) => project.SceneObjects.OrderBy(item => item.SharedPlacementId)
            .Select(item => (item.SharedPlacementId ?? throw new InvalidDataException("Missing shared placement identity."),
                item.Name, item.Path, item.FurnitureGroupId, item.Enabled, item.Initial.Value.Position,
                item.Initial.Value.Rotation, item.Initial.Value.Scale));

    private static void ReopenSavedHouse(string directory, Uri relay, AaaMirrorRuntime host, TimelineController hostEditor,
        TestGame hostGame, string layout, int expectedCount)
    {
        var freshGame = new TestGame { ModelsReady = true };
        using var freshEditor = freshGame.CreateEditor();
        freshGame.AttachScene(freshEditor);
        freshEditor.LoadSceneProject(Path.Combine(directory, "online-guest.gaaa"), SceneProjectSections.Objects);
        var staleDoor = Find(freshEditor, "Fixture door")!;
        Check(At(freshGame, staleDoor, 21), "a fresh editor reopens the on-disk guest project independently");
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", relay.AbsoluteUri);
        const string pendingPiece = "Resource pending in restored editor";
        bool resourceAvailable = false;
        string freshLayout = layout;
        var fresh = TestGame.CreateNetworkRuntime(freshEditor, TestGame.CreateLog(), () => "Restored workspace",
            hasSceneResource: entry => entry.Name != pendingPiece || resourceAvailable);
        try
        {
            fresh.Join(host.Snapshot.Invitation!);
            Wait(() => fresh.Snapshot.HasRoom && freshEditor.SceneObjects.Count == expectedCount &&
                Find(freshEditor, "Fixture door") is { } current && At(freshGame, current, 23) &&
                freshEditor.SceneObjects.Count(freshEditor.IsLiveSceneMirror) == expectedCount,
                "joining from the older disk save reuses every local row and applies the room's newer door position");
            freshEditor.LoadSceneProject(Path.Combine(directory, "online-guest.gaaa"), SceneProjectSections.Objects);
            Wait(() => Find(freshEditor, "Fixture door") is { } reloaded && freshEditor.IsRoomSceneReplica(reloaded) &&
                At(freshGame, reloaded, 23) && freshEditor.SceneObjects.Count == expectedCount,
                "reloading the file during the session rebinds the restored rows to confirmed room data");
            freshEditor.LoadSceneProject(Path.Combine(directory, "online-host.gaaa"), SceneProjectSections.Objects);
            Wait(() => Find(freshEditor, "Fixture door") is { } otherFile && freshEditor.IsRoomSceneReplica(otherFile) &&
                At(freshGame, otherFile, 23) && freshEditor.SceneObjects.Count(freshEditor.IsRoomSceneReplica) == expectedCount,
                "loading the other builder's file binds different local row IDs to the same room placements");
            var door = Find(freshEditor, "Fixture door")!;
            Move(freshEditor, door, 31);
            Wait(() => At(hostGame, Find(hostEditor, "Fixture door"), 31) && At(freshGame, door, 31),
                "editing a restored row reaches the other builder under its original shared identity");
            var copy = freshEditor.CloneSceneObject(door.Id)!;
            copy.Name = door.Name;
            Wait(() => hostEditor.SceneObjects.Count == expectedCount + 1 &&
                hostEditor.SceneObjects.Count(item => item.Name == door.Name) == 2,
                "an intentional copy with the identical furniture name and asset creates exactly one additional placement");
            var hostFile = SaveAndLoad(hostEditor, Path.Combine(directory, "rebuilt-host.gaaa"));
            var guestFile = SaveAndLoad(freshEditor, Path.Combine(directory, "rebuilt-guest.gaaa"));
            Check(hostFile.SceneObjects.Select(item => item.SharedPlacementId).Distinct().Count() == expectedCount + 1 &&
                SavedPlacements(hostFile).SequenceEqual(SavedPlacements(guestFile)),
                "both rebuilt room saves agree including independent same-name copies");

            Add(hostEditor, pendingPiece, 42);
            Wait(() => Find(freshEditor, pendingPiece) is { } item && freshEditor.IsLiveSceneMirror(item) &&
                !freshGame.SceneFrames.ContainsKey(item.Id), "the unavailable resource is confirmed but has no native object");
            freshLayout = "another-map.lvb";
            fresh.Leave();
            Wait(() => !fresh.Snapshot.HasRoom && !fresh.Snapshot.Busy, "the guest disconnects while the resource is pending");
            var pendingFile = SaveAndLoad(freshEditor, Path.Combine(directory, "pending-guest.gaaa"));
            var kept = pendingFile.SceneObjects.Single(item => item.Name == pendingPiece);
            Check(kept.Enabled && kept.Initial.Value.Position.X == 42 && !freshGame.SceneFrames.ContainsKey(kept.Id),
                "the disconnected editor saves the missing resource without creating it in the wrong layout");
            resourceAvailable = true;
            long hold = Environment.TickCount64 + 650;
            Wait(() => Environment.TickCount64 >= hold, "resource becomes available while another layout is loaded");
            Check(!freshGame.SceneFrames.ContainsKey(kept.Id), "resolving an asset in another layout leaves native output untouched");
            freshLayout = layout;
            Wait(() => At(freshGame, Find(freshEditor, pendingPiece), 42),
                "returning to the matching layout restores the retained furniture without a network connection");
        }
        finally { fresh.ShutdownOnFramework(); }

        void Wait(Func<bool> done, string label)
        {
            long deadline = Environment.TickCount64 + 20000;
            while (!done())
            {
                host.Advance(layout, _ => false);
                fresh.Advance(freshLayout, _ => false);
                if (Environment.TickCount64 >= deadline) throw new InvalidOperationException($"{label}: {host.Snapshot.Status} / {fresh.Snapshot.Status}");
                Thread.Sleep(10);
            }
            Check(true, label);
        }
    }

    private static SceneObjectEntry Add(TimelineController editor, string name, float x)
    {
        var entry = editor.AddSceneObject(SceneObjectKind.Furniture, "bg/fixture/house.sgb", displayName: name)!;
        Move(editor, entry, x);
        return entry;
    }

    private static void Move(TimelineController editor, SceneObjectEntry entry, float x)
    {
        var frame = editor.SceneObjectEditorFrame(entry).Clone();
        var value = frame.Value;
        value.Position = new Vector3(x, 0, 0);
        frame.Value = value;
        editor.UpdateSceneObjectFrame(entry, frame, beginEdit: true);
    }

    private static SceneObjectEntry? Find(TimelineController editor, string name) =>
        editor.SceneObjects.FirstOrDefault(entry => entry.Name == name);

    private static IEnumerable<(string Name, string Path, bool Enabled, string? Group, Vector3 Position, Quaternion Rotation, Vector3 Scale)> Archive(
        TimelineController editor) => editor.SceneObjectsArchive().OrderBy(entry => entry.Name, StringComparer.Ordinal)
            .Select(entry => (entry.Name, entry.Path, entry.Enabled, entry.FurnitureGroupId,
                entry.Initial.Value.Position, entry.Initial.Value.Rotation, entry.Initial.Value.Scale));

    private static bool At(TestGame game, SceneObjectEntry? entry, float x) =>
        entry != null && game.SceneFrames.TryGetValue(entry.Id, out var frame) && frame.Value.Position.X == x;

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
