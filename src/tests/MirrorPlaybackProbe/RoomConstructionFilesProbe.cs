using System.Diagnostics;
using TimelineRecorder.Mirror;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class RoomConstructionFilesProbe
{
    internal static void Run(string fixture, string directory, bool checkLimit)
    {
        if (checkLimit && (typeof(AaaMirrorRuntime).Assembly.GetManifestResourceInfo("AAA.MirrorRelayEndpoint") != null ||
            !Uri.TryCreate(Environment.GetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST"), UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback))
            throw new ArgumentException("The record size boundary is tested on a local relay.");
        Directory.CreateDirectory(directory);
        var source = TimelineIo.LoadSceneProject(fixture).SceneObjects;
        var originalGate = source.Single(x => x.Name == "格里达尼亚白狼门");
        var moon = source.Single(x => x.Name == "影之国巨月");
        var ship = source.Single(x => x.ModelParts?.Length == 141);
        var hostGame = new TestGame { ModelsReady = true };
        var guestGame = new TestGame { ModelsReady = true };
        using var host = hostGame.CreateEditor();
        using var guest = guestGame.CreateEditor();
        hostGame.AttachScene(host);
        guestGame.AttachScene(guest);
        var gate = host.AddSceneObject(originalGate.Kind, originalGate.Path, displayName: originalGate.Name, modelParts: originalGate.ModelParts)!;
        var guestShip = guest.AddSceneObject(ship.Kind, ship.Path, displayName: ship.Name, modelParts: ship.ModelParts)!;
        guestShip.PartTracks = ship.ClonePartTracks();
        var lamp = guest.AddSceneObject(moon.Kind, moon.Path, displayName: moon.Name)!;
        var house = guest.CreateSceneAssembly([guestShip.Id, lamp.Id], "朋友搭的房子")!;
        var a = TestGame.CreateNetworkRuntime(host, TestGame.CreateLog(), () => "Builder A", hasSceneResource: _ => true);
        var b = TestGame.CreateNetworkRuntime(guest, TestGame.CreateLog(), () => "Builder B", hasSceneResource: _ => true);
        const string layout = "bg/assembly-qa/fixture.lvb";
        try
        {
            a.Create();
            Until(() => a.Snapshot.Invitation != null, "create room");
            b.Join(a.Snapshot.Invitation!);
            Until(() => b.Snapshot.HasRoom && host.SceneObjects.Any(x => x.Name == lamp.Name) &&
                guest.SceneObjects.Any(x => x.Name == gate.Name), "both builders receive the other builder's objects");
            bool groups = a.SharesAssemblyGroups;
            Require(groups == b.SharesAssemblyGroups, "both publishers negotiated the same support for custom groups");
            Console.WriteLine($"NEGOTIATED sceneAssemblies={groups}");
            Until(() => host.SceneObjects.Any(x => x.Name == guestShip.Name), "ship metadata arrives");
            var remoteShip = host.SceneObjects.Single(x => x.Name == guestShip.Name);
            var remoteGate = guest.SceneObjects.Single(x => x.Name == gate.Name);
            if (!groups)
                Console.WriteLine($"OBSERVED White Wolf Gate parts={remoteGate.ModelParts?.Length ?? 0}/4; ship parts={remoteShip.ModelParts?.Length ?? 0}/141");
            host.RenameSceneObject(gate, "房主的白狼门");
            guest.RenameSceneObject(guestShip, "好友的飞艇");
            Until(() => gate.Name == "房主的白狼门" && guestShip.Name == "好友的飞艇" &&
                guest.SceneObjects.Any(x => x.SharedPlacementId == gate.SharedPlacementId && x.Name == gate.Name) &&
                host.SceneObjects.Any(x => x.SharedPlacementId == guestShip.SharedPlacementId && x.Name == guestShip.Name),
                "owner renames arrive in both directions");
            if (groups)
                Until(() => host.SceneObjects.Any(x => x.Name == house.Name && host.SceneAssemblyMembers(x.Id).Count == 2) &&
                    host.SceneObjects.Any(x => x.SharedPlacementId == guestShip.SharedPlacementId && x.ModelParts?.Length == 141) &&
                    guest.SceneObjects.Any(x => x.SharedPlacementId == gate.SharedPlacementId && x.ModelParts?.Length == 4),
                    "both editors receive the complete layout and parent");
            else
            {
                Require(b.Snapshot.SharedObjects!.Single(x => x.Id == house.Id).Detail?.Contains("仅共享组员") == true,
                    "the room panel explains the legacy relay's group coverage");
                var sharedGate = guest.SceneObjects.Single(x => x.SharedPlacementId == gate.SharedPlacementId);
                guest.RenameSceneObject(sharedGate, "未确认的名称");
                Require(!guest.CanRenameSceneObject(sharedGate) && sharedGate.Name == gate.Name,
                    "the old relay cannot leave an unconfirmed peer rename in the local save");
            }
            var part = guest.SceneAssemblyParts(guestShip).First(x => guestShip.PartTracks!.ContainsKey(x.Id));
            guest.SelectSceneObject(guestShip.Id);
            guest.SelectScenePart(part);
            guest.SetDirectorCurrentTime(3.25f, evaluate: false);
            var edit = guest.ScenePartEditorFrame().Clone();
            var value = edit.Value;
            value.Position = new(1.25f, 7.5f, -3.75f);
            edit.Value = value;
            guest.PreviewScenePart(edit);
            guest.AddScenePartKey();
            Until(() => host.SceneObjects.Single(x => x.Name == guestShip.Name).PartTracks?.GetValueOrDefault(part.Id)?
                .Any(k => k.Time == 3.25f && k.Value.Position == value.Position) == true, "editing one ship part reaches the other builder");
            if (checkLimit)
            {
                Require(!groups, "old relay selected for the metadata size boundary");
                var parts = guestShip.ModelParts!;
                guestShip.ModelParts = parts.Concat(parts).ToArray();
                Until(() => b.Snapshot.SharedObjects!.Single(x => x.Id == guestShip.Id).Detail?.Contains("48 KiB") == true,
                    "oversized layout is reported to the builder");
                Require(host.SceneObjects.Single(x => x.Name == guestShip.Name).ModelParts!.SequenceEqual(parts),
                    "the last complete remote layout survives an oversized draft");
                foreach (var (editor, side) in new[] { (host, "host"), (guest, "guest") })
                {
                    var saved = Reload(editor, "oversize-" + side).Single(x => x.SharedPlacementId == guestShip.SharedPlacementId);
                    Require(saved.ModelParts!.SequenceEqual(parts) && TimelineController.SamePartTracks(saved.PartTracks, guestShip.PartTracks),
                        "reopened " + side + " file preserves the last complete ship after a rejected draft");
                }
                Require(guestShip.ModelParts.Length == 2 * parts.Length, "the builder can continue repairing the oversized draft after saving");
                guestShip.ModelParts = parts.Skip(1).ToArray();
                Until(() => host.SceneObjects.Single(x => x.Name == guestShip.Name).ModelParts?.Length == parts.Length - 1 &&
                    b.Snapshot.SharedObjects!.Single(x => x.Id == guestShip.Id).Detail == null, "reducing the layout publishes it again");
                guestShip.ModelParts = parts;
                Until(() => host.SceneObjects.Single(x => x.Name == guestShip.Name).ModelParts?.Length == parts.Length, "the original layout is restored");
            }
            b.Leave();
            Until(() => !b.Snapshot.HasRoom && !b.Snapshot.Busy && a.Snapshot.HasRoom &&
                a.Snapshot.Roster.Members.All(m => m.Name != "Builder B" || !m.Online), "guest leaves while host stays in room");
            a.Leave();
            Until(() => !a.Snapshot.HasRoom && !a.Snapshot.Busy, "host closes private room");
            var hostRows = Reload(host, "host");
            var guestRows = Reload(guest, "guest");
            Require(guest.CanRenameSceneObject(guest.SceneObjects.Single(x => x.SharedPlacementId == gate.SharedPlacementId)),
                "the retained guest copy can be renamed after leaving");
            foreach (var row in new[] { gate, guestShip, lamp })
            {
                var first = hostRows.Single(x => x.Name == row.Name);
                var second = guestRows.Single(x => x.Name == row.Name);
                Require(first.SharedPlacementId != null && first.SharedPlacementId == second.SharedPlacementId &&
                    first.Path == row.Path && second.Path == row.Path, row.Name + " retains its name, resource and placement identity in both files");
                Require(first.ModelParts.AsSpan().SequenceEqual(row.ModelParts) &&
                    second.ModelParts.AsSpan().SequenceEqual(row.ModelParts), row.Name + " retains every original placement, rotation and door state in both files");
                Require(TimelineController.SamePartTracks(first.PartTracks, row.PartTracks) &&
                    TimelineController.SamePartTracks(second.PartTracks, row.PartTracks), row.Name + " retains the complete authored part animation in both files");
            }
            if (groups)
                Require(hostRows.Any(x => x.Name == house.Name && x.IsAssembly) && guestRows.Any(x => x.Name == house.Name && x.IsAssembly),
                    "both saved projects contain the custom parent");
        }
        finally { b.ShutdownOnFramework(); a.ShutdownOnFramework(); }

        List<SceneObjectEntry> Reload(TimelineController editor, string name)
        {
            var path = Path.Combine(directory, name + ".gaaa");
            editor.SceneProjectPath = path;
            editor.SaveSceneProject();
            using var reopened = new TestGame { ModelsReady = true }.CreateEditor();
            reopened.LoadSceneProject(path, SceneProjectSections.All);
            return reopened.SceneObjects.Select(x => x.Clone()).ToList();
        }

        void Until(Func<bool> done, string label)
        {
            var elapsed = Stopwatch.StartNew();
            while (!done())
            {
                a.Advance(layout, _ => false);
                b.Advance(layout, _ => false);
                if (elapsed.Elapsed.TotalSeconds > 45) throw new TimeoutException(label + ": " + a.Snapshot.Status + " / " + b.Snapshot.Status);
                Thread.Sleep(12);
            }
            Console.WriteLine("PASS " + label);
        }
    }

    private static void Require(bool value, string label)
    {
        if (!value) throw new InvalidDataException(label);
        Console.WriteLine("PASS " + label);
    }
}
