using System.Diagnostics;
using System.Numerics;
using System.Text;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class RoomSceneTrackProbe
{
    internal static void Run(Uri endpoint, string directory)
    {
        if (!endpoint.IsLoopback) throw new ArgumentException("Use the dedicated test relay.");
        Directory.CreateDirectory(directory);
        const string layout = "house-fixture.lvb";
        var hostGame = new TestGame { ModelsReady = true };
        var guestGame = new TestGame { ModelsReady = true };
        using var host = hostGame.CreateEditor();
        using var guest = guestGame.CreateEditor();
        hostGame.AttachScene(host);
        guestGame.AttachScene(guest);
        using var proxy = new NetworkDropProxy(endpoint);
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", endpoint.AbsoluteUri);
        var first = TestGame.CreateNetworkRuntime(host, TestGame.CreateLog(), hasSceneResource: _ => true);
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", proxy.Endpoint.AbsoluteUri);
        var second = TestGame.CreateNetworkRuntime(guest, TestGame.CreateLog(), () => "Fixture builder", hasSceneResource: _ => true);

        var door = host.AddSceneObject(SceneObjectKind.Furniture, "bg/fixture/door.sgb", displayName: "Animated door")!;
        var random = new Random(9128);
        for (int i = 0; i < 1500; i++)
        {
            var frame = door.Initial.Clone();
            frame.Id = Guid.NewGuid().ToString("N");
            frame.Time = i / 30f;
            var v = frame.Value;
            v.Position = new Vector3(random.NextSingle()*30, random.NextSingle()*20, random.NextSingle()*40);
            v.Color = new Vector4(random.NextSingle(), random.NextSingle(), random.NextSingle(), 1);
            frame.Value = v;
            door.Keys.Add(frame);
        }
        door.Normalize();
        var checkTrack = door.Clone();
        checkTrack.Id = "live-" + Guid.NewGuid().ToString("N");
        var payload = MirrorTimelinePayload.Pack(AaaSharedScene.Encode(checkTrack, layout));
        int wireBytes = Encoding.UTF8.GetByteCount(payload.GetRawText());
        Check(wireBytes > 64 * 1024 && payload.TryGetProperty("$aaaTrack", out _),
            $"the {door.Keys.Count}-key fixture exercises fragmented compressed transfer ({wireBytes} wire bytes)");

        var sky = host.AddSceneObject(SceneObjectKind.Model, "bg/fixture/sky.mdl", displayName: "Painted sky")!;
        host.SetSceneSkyLayer(sky, true);
        var sparks = guest.AddSceneObject(SceneObjectKind.StaticVfx, "vfx/fixture/sparks.avfx", displayName: "Timed sparks")!;
        sparks.LoopStaticVfx = true;
        guest.SetDirectorCurrentTime(.5f, evaluate: false);
        guest.AddSceneObjectKey(sparks.Id, cue: true);
        guest.SetDirectorCurrentTime(1.25f, evaluate: false);
        guest.AddSceneObjectKey(sparks.Id, cue: true, start: false);
        guest.SetSceneObjectTrackEnabled(sparks.Id, "scene-transform", false);
        var light = guest.AddSceneObject(SceneObjectKind.SpotLight, "", displayName: "Stage light")!;
        var glow = light.Initial.Clone();
        glow.Id = Guid.NewGuid().ToString("N");
        glow.Time = 2;
        glow.LightIntensity = 21;
        glow.LightAngle = 90;
        light.Keys.Add(glow);

        try
        {
            first.Create();
            Wait(() => first.Snapshot.Invitation != null, "host opens the authored scene room");
            second.Join(first.Snapshot.Invitation!);
            Wait(() => first.Snapshot.HasRoom && second.Snapshot.HasRoom && Find(guest, door.Name)?.Keys.Count == 1500,
                "guest receives the host's complete long furniture track");
            Wait(() => Find(host, sparks.Name)?.Cues.Count == sparks.Cues.Count && sparks.Cues.Count == 2,
                "host receives both VFX cues from its guest");
            Wait(() => Find(host, light.Name)?.Keys.Count == 1, "host receives the guest's light track");
            Wait(() => Find(guest, sky.Name)?.UseAsSkyLayer == true, "guest receives sky membership for the host's model");
            Both("online");
            CheckLegacyView(endpoint, first.Snapshot.Invitation!, door.SharedPlacementId!.Value).GetAwaiter().GetResult();

            // Exercise normal editor entry points after initial publication.
            var key = door.Keys[100];
            host.SetDirectorCurrentTime(key.Time, evaluate: false);
            host.SelectSceneObjectKey(door.Id, key.Id, cue: false);
            var edited = host.SceneObjectEditorFrame(door).Clone();
            var value = edited.Value;
            value.Position = new(65, 12, -5);
            edited.Value = value;
            host.UpdateSceneObjectFrame(door, edited, beginEdit: true);
            Wait(() => Find(guest, door.Name)?.Keys[100].Value.Position == value.Position &&
                       door.Keys[100].Value.Position == value.Position, "editing a selected furniture key updates that authored key on both sides");
            guest.SetSceneObjectTrackEnabled(sparks.Id, "scene-transform", true);
            guest.SetDirectorCurrentTime(3, evaluate: false);
            guest.AddSceneObjectKey(sparks.Id, cue: true);
            Wait(() => Find(host, sparks.Name) is { Cues.Count: 3 } remote && !remote.DisabledTracks.Contains("scene-transform") &&
                guest.ReadConfirmedRoomSceneTrack?.Invoke(sparks.Id) is { Cues.Count: 3 },
                "the guest's later cue and track-enable edit reach the host");
            Both("edited");

            proxy.HoldClientWrites(true);
            guest.SetDirectorCurrentTime(6, evaluate: false);
            guest.AddSceneObjectKey(sparks.Id, cue: true, start: false);
            Check(sparks.Cues.Count == 4 && Find(host, sparks.Name)?.Cues.Count == 3,
                "interrupting the guest's upload leaves its last cue unconfirmed");
            Both("unconfirmed");
            proxy.Disconnect();
            proxy.HoldClientWrites(false);
            Wait(() => !second.Snapshot.HasRoom && !second.Snapshot.Busy &&
                first.Snapshot.Roster.Members.All(member => member.Name != "Fixture builder"),
                "guest connection expires with both builders' tracks confirmed");
            Both("offline");
            host.SetDirectorCurrentTime(.75f, evaluate: true);
            guest.SetDirectorCurrentTime(.75f, evaluate: true);
            Check(Find(guest, door.Name)!.Sample(.75f).Value.Position == door.Sample(.75f).Value.Position &&
                Find(host, sparks.Name)!.Cues[1].Start == false, "retained door interpolates at the same time and the original stop cue remains available offline");

            using var reloaded = guestGame.CreateEditor();
            reloaded.LoadSceneProject(Path.Combine(directory, "offline-guest.gaaa"), SceneProjectSections.All);
            Check(Find(reloaded, door.Name)?.Keys.Count == 1500 && Find(reloaded, sky.Name)?.UseAsSkyLayer == true &&
                Find(reloaded, sparks.Name)?.Cues.Count == 3, "a fresh editor reopens the complete offline guest scene");
            second.Join(first.Snapshot.Invitation!);
            Wait(() => second.Snapshot.HasRoom && guest.SceneObjects.Count == 4 && Find(guest, door.Name)?.Keys.Count == 1500,
                "returning guest attaches to the original four placements");
            host.ClearSceneObjectTrack(door.Id, "scene-transform");
            Wait(() => Find(guest, door.Name)?.Keys.Count == 0 && host.ReadConfirmedRoomSceneTrack?.Invoke(door.Id) is { Keys.Count: 0 },
                "clearing an authored track propagates to the returning guest");
            first.Leave();
            Wait(() => !first.Snapshot.HasRoom && !second.Snapshot.HasRoom && !first.Snapshot.Busy && !second.Snapshot.Busy,
                "room closes cleanly");
            Both("closed");
        }
        finally { second.ShutdownOnFramework(); first.ShutdownOnFramework(); }

        void Both(string stage)
        {
            var left = Read(host, stage + "-host.gaaa");
            var right = Read(guest, stage + "-guest.gaaa");
            Check(left.SceneObjects.Count == 4 && right.SceneObjects.Count == 4 &&
                left.SceneObjects.All(row => right.SceneObjects.SingleOrDefault(other => other.SharedPlacementId == row.SharedPlacementId) is { } peer &&
                    row.SharedPlacementId != null && row.Name == peer.Name && row.Kind == peer.Kind && row.Path == peer.Path &&
                    row.LoopStaticVfx == peer.LoopStaticVfx && TimelineController.SameSceneTimeline(row, peer)),
                stage + " both real project files retain identical keys, cues, flags, authored initial values and placements");
        }

        SceneProjectFile Read(TimelineController editor, string file)
        {
            editor.SceneProjectPath = Path.Combine(directory, file);
            editor.SaveSceneProject();
            return TimelineIo.LoadSceneProject(editor.SceneProjectPath);
        }

        void Wait(Func<bool> condition, string label)
        {
            var deadline = Stopwatch.StartNew();
            while (!condition())
            {
                first.Advance(layout, _ => false);
                second.Advance(layout, _ => false);
                if (deadline.Elapsed.TotalSeconds > 15)
                {
                    Read(host, "failure-host.gaaa");
                    Read(guest, "failure-guest.gaaa");
                    throw new InvalidOperationException(label + " timed out. " + first.Snapshot.Status + " / " + second.Snapshot.Status);
                }
                Thread.Sleep(8);
            }
            Check(true, label);
        }
    }

    private static SceneObjectEntry? Find(TimelineController editor, string name) => editor.SceneObjects.FirstOrDefault(entry => entry.Name == name);

    private static async Task CheckLegacyView(Uri endpoint, string invitation, Guid door)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var member = await MirrorRoomMember.JoinShortCodeAsync(endpoint, invitation, "Compatibility reader", stop.Token)
            ?? throw new InvalidOperationException("Could not attach compatibility reader.");
        try
        {
            var (socket, hello) = await RelayConnection.OpenAsync(RelayConnection.Endpoint(endpoint, false),
                new OpenSession(TransportSocket.Version, member.RoomCode, ActorRoles: [], MemberId: member.Id,
                    MemberToken: member.Credential, ActorTracks: true, LargeTimelineTracks: true), stop.Token);
            using (socket)
            {
                Check(!hello.SceneObjectTracks, "an older subscription keeps its negotiated feature set");
                int placed = 0;
                bool ended = false;
                while (await TransportSocket.ReceiveAsync<Delivery>(socket, stop.Token, largeTracks: true) is { } item)
                {
                    if (TransportSocket.IsSceneObjectTrack(item.Key)) throw new InvalidDataException("Legacy reader received an authored track.");
                    if (item.Type == "project_upsert" && item.Key?.StartsWith("object:live-", StringComparison.Ordinal) == true) placed++;
                    if (item.Type == "snapshot_end") { ended = true; break; }
                }
                Check(ended && placed == 4, "the older reader receives all four ordinary placements in the mixed room");
            }
            using var writer = await MirrorPublisher.ConnectMemberAsync(member, stop.Token);
            var denied = await writer.UpsertAsync("live:" + door.ToString("N") + ":track", 0,
                System.Text.Json.JsonSerializer.SerializeToElement(new { }), stop.Token);
            Check(!denied.Accepted && denied.Reason == ActorAuthority.NoPermission,
                "a different builder's full track cannot overwrite the placement owner's confirmed keys");
        }
        finally { await member.LeaveAsync(stop.Token); }
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}

