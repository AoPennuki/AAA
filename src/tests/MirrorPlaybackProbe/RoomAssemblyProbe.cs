using System.Diagnostics;
using System.Numerics;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class RoomAssemblyProbe
{
    internal static void Run(Uri endpoint, string fixture, string directory)
    {
        if (!endpoint.IsLoopback) throw new ArgumentException("Use the isolated acceptance relay.");
        Directory.CreateDirectory(directory);
        const string layout = "assembly-fixture.lvb";
        var hostGame = new TestGame { ModelsReady = true };
        var guestGame = new TestGame { ModelsReady = true };
        using var host = hostGame.CreateEditor();
        using var guest = guestGame.CreateEditor();
        hostGame.AttachScene(host);
        guestGame.AttachScene(guest);
        host.LoadSceneProject(fixture, SceneProjectSections.All);
        var original = TimelineIo.LoadSceneProject(fixture).SceneObjects;
        int models = original.Sum(x => x.ModelParts?.Length ?? 0);
        int tracks = original.Sum(x => x.PartTracks?.Count ?? 0);
        Check(original.Count == 10 && models == 240 && tracks == 7, "real source project has 10 rows, 240 original placements and 7 part tracks");
        var wall = guest.AddSceneObject(SceneObjectKind.Model, original[0].Path, displayName: "访客的墙")!;
        var door = guest.AddSceneObject(SceneObjectKind.Model, original[0].Path, displayName: "访客的门")!;
        var home = guest.CreateSceneAssembly([wall.Id, door.Id], "访客搭的房子")!;
        void Save(TimelineController editor, string name)
        {
            editor.SceneProjectPath = Path.Combine(directory, name + ".gaaa");
            editor.SaveSceneProject();
        }
        using var proxy = new NetworkDropProxy(endpoint);
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", endpoint.AbsoluteUri);
        var first = TestGame.CreateNetworkRuntime(host, TestGame.CreateLog(), hasSceneResource: _ => true);
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", proxy.Endpoint.AbsoluteUri);
        var second = TestGame.CreateNetworkRuntime(guest, TestGame.CreateLog(), () => "Fixture builder", hasSceneResource: _ => true);
        using var lateEditor = new TestGame { ModelsReady = true }.CreateEditor();
        AaaMirrorRuntime? late = null;
        try
        {
            first.Create();
            Wait(() => first.Snapshot.Invitation != null, "host created the room with the original grouped project open");
            second.Join(first.Snapshot.Invitation!);
            Wait(() => host.SceneObjects.Count == 13 && guest.SceneObjects.Count == 13 &&
                guest.SceneObjects.Sum(x => x.ModelParts?.Length ?? 0) == models &&
                guest.SceneObjects.Sum(x => x.PartTracks?.Count ?? 0) == tracks &&
                Joined(host) && Joined(guest), "both receive the original layouts and both custom parent groups with their members");
            Both("online");
            CheckPreviousReader(endpoint, first.Snapshot.Invitation!, host.SceneObjects).GetAwaiter().GetResult();
            var ship = host.SceneObjects.Single(x => x.ModelParts?.Length == 141);
            var remoteShip = guest.SceneObjects.Single(x => x.ModelParts?.Length == 141);
            Check(ship.ModelParts!.SequenceEqual(remoteShip.ModelParts!) &&
                ship.ModelParts.GroupBy(x => x.Path).Any(g => g.Count() > 1), "all 141 placements of the airship retain their individual transforms, including repeated assets");
            Check(guest.SceneObjects.Any(x => x.Name == "影之国巨月" && x.ModelParts == null) &&
                guest.SceneObjects.Any(x => x.Name == "格里达尼亚白狼门" && x.ModelParts?.Length == 4),
                "the single moon and the original White Wolf Gate retain their Chinese names and load types");
            Check(guest.SceneObjects.Where(x => x.Id != "" && x.ModelParts != null).SelectMany(x => x.ModelParts!).Any(x => x.InitialDoorState == SceneModelDoorState.Open) &&
                guest.SceneObjects.SelectMany(x => x.ModelParts ?? []).Any(x => x.InitialDoorState == SceneModelDoorState.Closed), "open and closed native door variants survive the room wire");
            var part = host.SceneAssemblyParts(ship).First(x => ship.PartTracks!.ContainsKey(x.Id));
            host.SelectSceneObject(ship.Id);
            host.SelectScenePart(part);
            host.SetDirectorCurrentTime(3.25f, evaluate: false);
            var edit = host.ScenePartEditorFrame().Clone();
            var transform = edit.Value;
            transform.Position = new Vector3(7.25f, 8.5f, -5);
            edit.Value = transform;
            host.PreviewScenePart(edit);
            host.AddScenePartKey();
            host.RenameSceneObject(ship, "影之国飞艇 · 合建测试");
            guest.RenameSceneObject(home, "访客命名的房子");
            Wait(() => guest.SceneObjects.Any(x => x.Name == "影之国飞艇 · 合建测试" &&
                x.PartTracks?.GetValueOrDefault(part.Id)?.Any(k => k.Time == 3.25f && k.Value.Position == transform.Position) == true) &&
                host.SceneObjects.Any(x => x.Name == "访客命名的房子"), "a selected repeated model's new part key and both builders' renamed groups arrive");
            guest.RenameSceneObject(guest.SceneObjects.Single(x => x.ModelParts?.Length == 141), "影之国飞艇 · 访客命名");
            host.RenameSceneObject(host.SceneObjects.Single(x => x.Name == "访客命名的房子"), "房主与访客的房子");
            Wait(() => ship.Name == "影之国飞艇 · 访客命名" && home.Name == "房主与访客的房子" &&
                guest.SceneObjects.Any(x => x.Name == ship.Name) && host.SceneObjects.Any(x => x.Name == home.Name),
                "each builder can rename the other builder's existing assembly through the editor");
            var remoteWall = host.SceneObjects.Single(x => x.Name == wall.Name);
            var manual = guest.SceneObjectEditorFrame(home).Clone();
            var move = manual.Value;
            var translation = new Vector3(4, 0, -3);
            move.Position += translation;
            manual.Value = move;
            var wallBefore = guestGame.SceneFrames[wall.Id].Value.Position;
            guest.UpdateSceneObjectFrame(home, manual, beginEdit: true);
            Wait(() => guestGame.SceneFrames.TryGetValue(wall.Id, out var a) && hostGame.SceneFrames.TryGetValue(remoteWall.Id, out var b) &&
                Vector3.Distance(a.Value.Position, wallBefore + translation) < .0001f &&
                Vector3.Distance(b.Value.Position, wallBefore + translation) < .0001f,
                "moving the guest assembly applies the parent transform exactly once to both driver outputs");
            Both("edited");
            var temporaryA = guest.AddSceneObject(SceneObjectKind.Model, wall.Path, displayName: "临时墙甲")!;
            var temporaryB = guest.AddSceneObject(SceneObjectKind.Model, wall.Path, displayName: "临时墙乙")!;
            var temporaryGroup = guest.CreateSceneAssembly([temporaryA.Id, temporaryB.Id], "临时施工组")!;
            Wait(() => host.SceneObjects.Any(e => e.Name == temporaryGroup.Name && host.SceneAssemblyMembers(e.Id).Count == 2),
                "a new group is shared with both of its members");
            Save(host, "before-deletions");
            guest.RemoveSceneObject(temporaryGroup.Id);
            Wait(() => host.SceneObjects.Count == 15 && host.SceneObjects.All(e => e.Name != temporaryGroup.Name) &&
                host.SceneObjects.Where(e => e.Name == temporaryA.Name || e.Name == temporaryB.Name).All(e => e.ParentAssemblyId == null),
                "explicitly ungrouping removes the group on both editors and preserves both ungrouped members");
            guest.RemoveSceneObject(temporaryA.Id);
            guest.RemoveSceneObject(temporaryB.Id);
            Wait(() => host.SceneObjects.Count == 13 && guest.SceneObjects.Count == 13,
                "explicitly deleting the temporary placements removes them on both editors");
            guest.UndoTimelineEdit();
            Wait(() => guest.SceneObjects.Any(e => e.Id == temporaryB.Id) &&
                host.SceneObjects.Count(e => e.SharedPlacementId == temporaryB.SharedPlacementId) == 1,
                "the builder can undo a confirmed delete and restore the same placement once");
            guest.RemoveSceneObject(temporaryB.Id);
            Wait(() => host.SceneObjects.Count == 13 && guest.SceneObjects.Count == 13, "deleting the restored placement is confirmed");
            lateEditor.LoadSceneProject(Path.Combine(directory, "before-deletions.gaaa"), SceneProjectSections.All);
            Check(lateEditor.SceneObjects.Count == 16, "the returning editor starts with all three previously deleted rows in its stale file");
            late = TestGame.CreateNetworkRuntime(lateEditor, TestGame.CreateLog(), () => "Returning builder", hasSceneResource: _ => true);
            late.Join(first.Snapshot.Invitation!);
            Wait(() => late.Snapshot.HasRoom && lateEditor.SceneObjects.Count == 13 && Joined(lateEditor) && host.SceneObjects.Count == 13 &&
                lateEditor.SceneObjects.All(row => row.SharedPlacementId != temporaryGroup.SharedPlacementId &&
                    row.SharedPlacementId != temporaryA.SharedPlacementId && row.SharedPlacementId != temporaryB.SharedPlacementId),
                "rejoining from a stale saved archive reconciles the three deletions and keeps other builders' groups");
            late.Leave();
            Wait(() => !late.Snapshot.Busy && !late.Snapshot.HasRoom, "the returning editor exits cleanly");
            proxy.Disconnect();
            Wait(() => !second.Snapshot.HasRoom && !second.Snapshot.Busy &&
                first.Snapshot.Roster.Members.All(m => m.Name != "Fixture builder"), "visitor connection expired");
            Both("offline");
            using var fresh = guestGame.CreateEditor();
            fresh.LoadSceneProject(Path.Combine(directory, "offline-guest.gaaa"), SceneProjectSections.All);
            Check(Joined(fresh) && fresh.SceneObjects.Count == 13 && fresh.SceneObjects.Single(x => x.Name == ship.Name).PartTracks![part.Id]
                .Any(k => k.Time == 3.25f && k.Value.Position == transform.Position), "a fresh editor restores names, groups, layouts and the edited part after disconnect");
            second.Join(first.Snapshot.Invitation!);
            Wait(() => second.Snapshot.HasRoom && guest.SceneObjects.Count == 13 && Joined(guest), "guest reconnects without duplicating a group or its members");
            first.Leave();
            Wait(() => !first.Snapshot.HasRoom && !second.Snapshot.HasRoom && !first.Snapshot.Busy && !second.Snapshot.Busy, "room closes");
            Both("closed");
        }
        finally { late?.ShutdownOnFramework(); second.ShutdownOnFramework(); first.ShutdownOnFramework(); }

        bool Joined(TimelineController editor) => editor.SceneObjects.Count(x => x.IsAssembly) == 2 &&
            editor.SceneObjects.Where(x => x.IsAssembly).All(x => editor.SceneAssemblyMembers(x.Id).Count == 2);

        void Both(string stage)
        {
            Save(host, stage + "-host");
            Save(guest, stage + "-guest");
            var a = TimelineIo.LoadSceneProject(Path.Combine(directory, stage + "-host.gaaa")).SceneObjects;
            var b = TimelineIo.LoadSceneProject(Path.Combine(directory, stage + "-guest.gaaa")).SceneObjects;
            Check(a.Count == 13 && b.Count == 13 && a.All(x => x.SharedPlacementId.HasValue) &&
                a.Select(x => x.SharedPlacementId).Distinct().Count() == 13, stage + " both project files contain the same number of distinct shared objects");
            foreach (var row in a)
            {
                var peer = b.Single(x => x.SharedPlacementId == row.SharedPlacementId);
                Guid? Parent(List<SceneObjectEntry> rows, SceneObjectEntry item) =>
                    item.ParentAssemblyId == null ? null : rows.Single(x => x.Id == item.ParentAssemblyId && x.IsAssembly).SharedPlacementId;
                if (row.Name != peer.Name || row.Kind != peer.Kind || row.Path != peer.Path || Parent(a,row) != Parent(b,peer) ||
                    !row.ModelParts.AsSpan().SequenceEqual(peer.ModelParts) || row.AssemblyPivot != peer.AssemblyPivot)
                    throw new InvalidDataException(stage + ": different placements or names for " + row.Name);
                var comparison = peer.Clone();
                comparison.ParentAssemblyId = row.ParentAssemblyId;
                if (!TimelineController.SameSceneTimeline(row,comparison))
                    throw new InvalidDataException(stage + ": different tracks for " + row.Name);
            }
            Check(true, stage + " names, parent links, pivot, resource paths, initial door state, part placements and complete animation tracks match");
        }

        void Wait(Func<bool> condition, string label)
        {
            var elapsed = Stopwatch.StartNew();
            while (!condition())
            {
                first.Advance(layout, _ => false);
                second.Advance(layout, _ => false);
                late?.Advance(layout, _ => false);
                if (elapsed.Elapsed.TotalSeconds > 17)
                {
                    Save(host, "failure-host"); Save(guest, "failure-guest");
                    throw new Exception(label + " timed out: " + first.Snapshot.Status + " / " + second.Snapshot.Status);
                }
                Thread.Sleep(8);
            }
            Check(true, label);
        }
    }

    private static async Task CheckPreviousReader(Uri endpoint, string invitation, IReadOnlyList<SceneObjectEntry> entries)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        var member = await MirrorRoomMember.JoinShortCodeAsync(endpoint, invitation, "Previous assembly reader", token)
            ?? throw new InvalidOperationException("Could not attach previous reader.");
        try
        {
            var (socket, hello) = await RelayConnection.OpenAsync(RelayConnection.Endpoint(endpoint, false),
                new OpenSession(TransportSocket.Version, member.RoomCode, ActorRoles: [], MemberId: member.Id,
                    MemberToken: member.Credential, ActorTracks: true, LargeTimelineTracks: true,
                    SceneObjectTracks: true, ExtendedDutyActors: true), token);
            using (socket)
            {
                Check(hello.SceneObjectTracks && !hello.SceneAssemblies, "the previous scene-track client can join without negotiating assembly support");
                var expected = entries.Where(e => !e.IsAssembly).Select(e => "object:live-" + e.SharedPlacementId!.Value.ToString("N")).ToHashSet();
                var seen = new HashSet<string>();
                while (await TransportSocket.ReceiveAsync<Delivery>(socket, token, largeTracks: true) is { } item)
                {
                    if (item.Type == "snapshot_end")
                    {
                        Check(seen.SetEquals(expected), "the previous client receives all eleven ordinary rows and no unknown assembly kind");
                        return;
                    }
                    if (item.Type == "project_upsert" && item.Key?.StartsWith("object:live-", StringComparison.Ordinal) == true)
                        seen.Add(item.Key);
                }
                throw new InvalidDataException("Previous reader did not receive the completed snapshot.");
            }
        }
        finally { await member.LeaveAsync(token); }
    }

    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidDataException(label);
        Console.WriteLine("PASS " + label);
    }
}
