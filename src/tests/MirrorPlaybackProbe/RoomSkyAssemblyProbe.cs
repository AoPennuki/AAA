using System.Diagnostics;
using System.Text.Json;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Mirror;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class RoomSkyAssemblyProbe
{
    internal static void Run(Uri endpoint, string fixture, string directory)
    {
        if (!endpoint.IsLoopback) throw new ArgumentException("Use an isolated relay.");
        Directory.CreateDirectory(directory);
        var hostGame = new TestGame();
        var guestGame = new TestGame();
        using var host = hostGame.CreateEditor();
        using var guest = guestGame.CreateEditor();
        hostGame.AttachScene(host);
        guestGame.AttachScene(guest);
        var original = TimelineIo.LoadSceneProject(fixture).SceneObjects;
        CheckOlderPublisherLayout(original.Single(x => x.Name == "格里达尼亚白狼门"), directory);
        CheckWire(endpoint, legacy: false).GetAwaiter().GetResult();
        SceneObjectEntry AddOriginal(TimelineController editor, string name)
        {
            var source = original.Single(x => x.Name == name);
            return editor.AddSceneObject(source.Kind, source.Path, displayName: source.Name, modelParts: source.ModelParts)!;
        }
        var moon = AddOriginal(host, "影之国巨月");
        var ship = AddOriginal(host, "影之国飞艇");
        var group = host.CreateSceneAssembly([moon.Id, ship.Id], "夜空布景")!;
        const string gateName = "格里达尼亚白狼门";
        const string editedGateName = "格里达尼亚白狼门 · 东门";
        var editedGatePosition = new System.Numerics.Vector3(17.5f, 4, -2);
        Check(host.CanUseAsSkyLayer(group), "the original assembly can be marked as one custom sky layer");
        host.SetCustomSky(true);
        host.SetSceneSkyLayer(group, true);
        host.SetCustomSky(false);
        Check(!hostGame.SceneFrames.ContainsKey(moon.Id) && !hostGame.SceneFrames.ContainsKey(ship.Id),
            "original weather hides both marked members, keeping their authored objects");
        host.SetCustomSky(true);
        Check(hostGame.SceneFrames.ContainsKey(moon.Id) && hostGame.SceneFrames.ContainsKey(ship.Id),
            "custom weather restores both members");
        guest.SetCustomSky(false);
        const string layout = "bg/sky/common.lvb";
        const string otherLayout = "bg/sky/other.lvb";
        string? guestLayout = otherLayout;
        using var proxy = new NetworkDropProxy(endpoint);
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", endpoint.AbsoluteUri);
        var first = TestGame.CreateNetworkRuntime(host, TestGame.CreateLog(), hasSceneResource: _ => true);
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", proxy.Endpoint.AbsoluteUri);
        var second = TestGame.CreateNetworkRuntime(guest, TestGame.CreateLog(), () => "Sky builder", hasSceneResource: _ => true);
        try
        {
            first.Create();
            Wait(() => first.Snapshot.Invitation != null, "host has a room");
            second.Join(first.Snapshot.Invitation!);
            Wait(() => second.Snapshot.HasRoom && guest.SceneObjects.Any(e => e.UseAsSkyLayer),
                "a guest in another layout can receive the authored assembly");
            PumpFor(700);
            Check(guest.WorldTimeline.CustomSkyEnabled == false && Absent(guestGame, guest),
                "the host sky does not change a guest's different map");
            guestLayout = layout;
            second.Advance(guestLayout, _ => false);
            var guestGate = AddOriginal(guest, gateName);
            Wait(() => guest.WorldTimeline.CustomSkyEnabled == true && Present(hostGame, host) && Present(guestGame, guest) &&
                guest.SceneObjects.Any(x => x.IsAssembly && x.UseAsSkyLayer) && host.SceneObjects.Any(x => x.Name == gateName && x.ModelParts?.Length == 4),
                "late join adopts the host sky, group members and ordinary set dressing on returning to the same layout");
            guest.SetCustomSky(false);
            guest.SceneProjectPath = Path.Combine(directory, "pending-guest.gaaa");
            guest.SaveSceneProject();
            Check(TimelineIo.LoadSceneProject(guest.SceneProjectPath).World.CustomSkyEnabled == true,
                "saving before the outgoing mode is acknowledged retains the confirmed sky");
            Wait(() => host.WorldTimeline.CustomSkyEnabled == false && Absent(hostGame, host) && Absent(guestGame, guest) &&
                Ordinary(hostGame, host) && Ordinary(guestGame, guest), "guest switches both scenes to game weather while the ordinary gate stays visible");
            Both("native", false);
            guest.SetCustomSky(true);
            Wait(() => host.WorldTimeline.CustomSkyEnabled == true && Present(hostGame, host) && Present(guestGame, guest),
                "guest turns the assembled sky on again");
            guestLayout = null;
            second.Advance(guestLayout, _ => false);
            host.SetCustomSky(false);
            Wait(() => Absent(hostGame, host), "host switches while the other builder is loading");
            guestLayout = otherLayout;
            PumpFor(800);
            Check(guest.WorldTimeline.CustomSkyEnabled == true,
                "the old layout's incoming change does not apply in another map");
            Check(Ordinary(hostGame, host) && host.SceneObjects.Single(e => e.Name == gateName).ModelParts?.Length == 4,
                "travelling does not move the four-piece gate away from the host's building site");
            var hostGate = host.SceneObjects.Single(e => e.Name == gateName);
            var frame = host.SceneObjectEditorFrame(hostGate).Clone();
            var move = frame.Value;
            move.Position = editedGatePosition;
            frame.Value = move;
            host.UpdateSceneObjectFrame(hostGate, frame, beginEdit: true);
            host.RenameSceneObject(hostGate, editedGateName);
            Wait(() => guestGate.Name == editedGateName &&
                guest.ReadConfirmedRoomSceneFrame?.Invoke(guestGate)?.Value.Position == editedGatePosition,
                "the absent builder receives the host's confirmed new gate name and position");
            Both("away", true);
            guestLayout = layout;
            Wait(() => guest.WorldTimeline.CustomSkyEnabled == false && Absent(guestGame, guest),
                "on returning to the matching layout the guest takes its confirmed setting");
            host.SetCustomSky(true);
            Wait(() => guest.WorldTimeline.CustomSkyEnabled == true && Present(guestGame, guest), "both see the same assembled sky before disconnecting");
            proxy.HoldClientWrites(true);
            try
            {
                guest.SetCustomSky(false);
                Wait(() => proxy.HeldClientWrites > 0, "visitor's first sky edit is held in flight");
                guest.SetCustomSky(true);
                PumpFor(125);
            }
            finally { proxy.HoldClientWrites(false); }
            PumpFor(750);
            Check(host.CustomSkyActive && guest.CustomSkyActive && Present(hostGame, host) && Present(guestGame, guest),
                "two quick changes converge on the visitor's final choice");
            proxy.Disconnect();
            Wait(() => !second.Snapshot.HasRoom && !second.Snapshot.Busy && first.Snapshot.Roster.Members.All(m => m.Name != "Sky builder"),
                "visitor disconnect expires on the independent relay");
            Both("disconnected", true);
            first.Leave();
            Wait(() => !first.Snapshot.HasRoom && !first.Snapshot.Busy, "host closes the room");
            Both("closed", true);
            foreach (var owner in new[] { "host", "guest" })
            {
                var game = new TestGame();
                using var reopened = game.CreateEditor();
                game.AttachScene(reopened);
                reopened.LoadSceneProject(Path.Combine(directory, "closed-" + owner + ".gaaa"), SceneProjectSections.All);
                Check(reopened.WorldTimeline.CustomSkyEnabled == true && Present(game, reopened) && Ordinary(game, reopened),
                    owner + " can reopen and see the entire house and the tagged group offline");
                var savedGroup = reopened.SceneObjects.Single(x => x.IsAssembly);
                reopened.RemoveSceneObject(savedGroup.Id);
                reopened.SetCustomSky(false);
                Check(Absent(game, reopened) && reopened.SceneObjects.Count(x => x.UseAsSkyLayer) == 2 && Ordinary(game, reopened),
                    owner + " can dissolve the saved group and its children keep the sky assignment");
            }
        }
        finally { second.ShutdownOnFramework(); first.ShutdownOnFramework(); }

        void Both(string stage, bool mode)
        {
            foreach (var (editor, owner) in new[] { (host, "host"), (guest, "guest") })
            {
                editor.SceneProjectPath = Path.Combine(directory, $"{stage}-{owner}.gaaa");
                editor.SaveSceneProject();
                var file = TimelineIo.LoadSceneProject(editor.SceneProjectPath);
                var parent = file.SceneObjects.Single(e => e.IsAssembly);
                bool? expectedSky = stage == "away" && owner == "host" ? false : mode;
                var savedGate = file.SceneObjects.SingleOrDefault(x => x.Name == (stage == "native" ? gateName : editedGateName));
                Check(file.World.CustomSkyEnabled == expectedSky && parent.UseAsSkyLayer && parent.Name == group.Name &&
                    file.SceneObjects.Count(x => x.ParentAssemblyId == parent.Id) == 2 &&
                    savedGate is { UseAsSkyLayer: false, ModelParts.Length: 4 } &&
                    (stage == "native" || savedGate.Initial.Value.Position == editedGatePosition) &&
                    file.SceneObjects.Any(x => x.Name == ship.Name && x.ModelParts?.Length == 141), stage + " " + owner + " archive retains mode, group, 141 ship placements and the ordinary gate");
            }
        }
        void Pump()
        {
            first.Advance(layout, _ => false);
            second.Advance(guestLayout, _ => false);
            Thread.Sleep(8);
        }
        void PumpFor(int ms) { var sw = Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < ms) Pump(); }
        void Wait(Func<bool> predicate, string label)
        {
            var sw = Stopwatch.StartNew();
            do
            {
                Pump();
                if (predicate()) { Check(true, label); return; }
            } while (sw.ElapsedMilliseconds < 14000);
            throw new InvalidDataException(label + " timed out: " + first.Snapshot.Status + "/" + second.Snapshot.Status);
        }
        static bool Present(TestGame game, TimelineController editor) =>
            editor.SceneObjects.Count(e => (e.Name is "影之国巨月" or "影之国飞艇") && game.SceneFrames.ContainsKey(e.Id)) == 2;
        static bool Absent(TestGame game, TimelineController editor) =>
            editor.SceneObjects.Count(e => (e.Name is "影之国巨月" or "影之国飞艇") && !game.SceneFrames.ContainsKey(e.Id)) == 2;
        static bool Ordinary(TestGame game, TimelineController editor) =>
            editor.SceneObjects.Any(e => e.ModelParts?.Length == 4 && game.SceneFrames.ContainsKey(e.Id));
    }
    private static void CheckOlderPublisherLayout(SceneObjectEntry source, string directory)
    {
        const string before = "bg/old.lvb", after = "bg/new.lvb";
        var full = source.Clone();
        full.Id = "live-" + Guid.NewGuid().ToString("N");
        full.ParentAssemblyId = null;
        var live = full.Clone(includeTracks: false);
        string meta = AaaSharedScene.Key(full.Id), track = AaaSharedScene.LiveKey(full.Id, "track");
        var game = new TestGame();
        using var editor = game.CreateEditor();
        game.AttachScene(editor);
        var adapter = new AaaSharedScene(editor);
        MirrorReplicaView Frame(string metaLayout, string trackLayout, int version) => new(version, null,
            new Dictionary<string, JsonElement>
            {
                [meta] = AaaSharedScene.Encode(live, metaLayout, null, null, requiresModelParts: true),
                [track] = MirrorTimelinePayload.Pack(AaaSharedScene.Encode(full, trackLayout))
            }, null)
        {
            ProjectRevisions = new Dictionary<string, long> { [meta] = version - 1, [track] = trackLayout == before ? 1 : version }
        };
        var roles = new Dictionary<Guid, MirrorLocalRole>();
        adapter.Apply(Frame(before, before, 2), before, roles, _ => true);
        Check(game.SceneFrames.ContainsKey(full.Id), "previous publisher's complete four-part gate is applied");
        var pending = adapter.Apply(Frame(after, before, 3), after, roles, _ => true).Single();
        Check(pending.Status == AaaSceneObjectStatus.ResourcePending && !game.SceneFrames.ContainsKey(full.Id),
            "a sparse update from the previous publisher waits for a matching layout before rendering");
        editor.SceneProjectPath = Path.Combine(directory, "previous-publisher-pending.gaaa");
        editor.SaveSceneProject();
        Check(TimelineIo.LoadSceneProject(editor.SceneProjectPath).SceneObjects.Single().ModelParts!.SequenceEqual(full.ModelParts!),
            "saving between older metadata and track packets retains every confirmed gate part");
        adapter.DetachFromController();
        editor.UpdateRetainedPlacements(after, _ => true);
        Check(!game.SceneFrames.ContainsKey(full.Id), "an interrupted update cannot spawn the archived gate in an unconfirmed layout");
        Thread.Sleep(520);
        editor.UpdateRetainedPlacements(before, _ => true);
        Check(game.SceneFrames.ContainsKey(full.Id), "returning to the last complete layout restores the archived gate");
    }

    internal static async Task CheckWire(Uri endpoint, bool legacy)
    {
        if (!endpoint.IsLoopback) throw new ArgumentException("Use an isolated relay.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var publisher = await MirrorPublisher.ConnectRoomAsync(endpoint, token);
        var owner = publisher.RoomAccess!.Member;
        var invite = await owner.OpenNetworkRoomAsync(token);
        Check(publisher.SupportsSceneSkyModes != legacy, "sky sharing follows the relay's negotiated capability");
        if (legacy) return;
        const string layout = "bg/sky/transport.lvb";
        string key = RoomSkyMode.Key(layout);
        JsonElement Mode(string id, bool enabled) => JsonSerializer.SerializeToElement(new { layout = id, custom = enabled });
        var first = await publisher.UpsertAsync(key, 0, Mode(layout, true), token);
        Check(first.Accepted, "network room accepts its first versioned sky setting");
        var member = await MirrorRoomMember.JoinShortCodeAsync(endpoint, invite.DisplayCode, "Environment editor", token)
            ?? throw new InvalidOperationException("Could not join the sky test room.");
        try
        {
            using var writer = await MirrorPublisher.ConnectMemberAsync(member, token);
            var collision = await writer.UpsertAsync(key, 0, Mode(layout, false), token);
            Check(!collision.Accepted && collision.ProjectRevision == first.ProjectRevision, "a stale sky version cannot replace a confirmed setting");
            var mismatched = await writer.UpsertAsync(key, first.ProjectRevision!.Value, Mode("other.lvb", false), token);
            Check(!mismatched.Accepted, "a layout cannot write another layout's record");
            var bad = await writer.UpsertAsync(key, first.ProjectRevision.Value, JsonSerializer.SerializeToElement(new { layout, custom = "invalid" }), token);
            Check(!bad.Accepted, "invalid environment values do not replace the confirmed mode");
            var updated = await writer.UpsertAsync(key, first.ProjectRevision.Value, Mode(layout, false), token);
            Check(updated.Accepted, "an admitted builder can commit a fresh sky change");
        }
        finally { await member.LeaveAsync(token); }
        using var genericEditor = await MirrorProjectEditor.ConnectRoomAsync(owner, token);
        var generic = await genericEditor.RemoveAsync(key, first.ProjectRevision!.Value, token);
        Check(!generic.Accepted && generic.Reason == "Use the room sky publisher", "generic project edits cannot bypass versioned sky writes");
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidDataException(label);
        Console.WriteLine("PASS " + label);
    }
}
