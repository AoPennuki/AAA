using System.Diagnostics;
using System.Numerics;
using TimelineRecorder.Mirror;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class RoomLayoutReceiptProbe
{
    internal static void Run(string fixture, string directory)
    {
        Directory.CreateDirectory(directory);
        var catalog = TimelineIo.LoadSceneProject(fixture).SceneObjects;
        var gate = catalog.Single(row => row.Name == "格里达尼亚白狼门");
        var moon = catalog.Single(row => row.Name == "影之国巨月");
        var first = new TestGame { ModelsReady = true };
        var second = new TestGame { ModelsReady = true };
        using var host = first.CreateEditor();
        using var guest = second.CreateEditor();
        first.AttachScene(host);
        second.AttachScene(guest);
        var prop = host.AddSceneObject(moon.Kind, moon.Path, displayName: moon.Name)!;
        var owner = guest.AddSceneObject(gate.Kind, gate.Path, displayName: gate.Name, modelParts: gate.ModelParts)!;
        owner.PartTracks = gate.ClonePartTracks();
        var rootKey = owner.Initial.Clone();
        rootKey.Id = Guid.NewGuid().ToString("N");
        rootKey.Time = 1.75f;
        owner.Keys.Add(rootKey);

        const string endpointVariable = "AAA_MIRROR_LOOPBACK_TEST";
        var endpoint = Environment.GetEnvironmentVariable(endpointVariable);
        var a = TestGame.CreateNetworkRuntime(host, TestGame.CreateLog(), () => "Receipt host", hasSceneResource: _ => true);
        using var proxy = typeof(AaaMirrorRuntime).Assembly.GetManifestResourceInfo("AAA.MirrorRelayEndpoint") == null &&
            Uri.TryCreate(endpoint, UriKind.Absolute, out var relay) && relay.IsLoopback ? new NetworkDropProxy(relay) : null;
        AaaMirrorRuntime b;
        try
        {
            if (proxy != null) Environment.SetEnvironmentVariable(endpointVariable, proxy.Endpoint.AbsoluteUri);
            b = new(guest, TestGame.CreateLog(), () => "Receipt guest", hasSceneResource: _ => true);
        }
        finally { Environment.SetEnvironmentVariable(endpointVariable, endpoint); }
        try
        {
            a.Create();
            Until(() => a.Snapshot.Invitation != null, "host opened a private room");
            b.Join(a.Snapshot.Invitation!);
            Until(() => owner.SharedPlacementId != null && prop.SharedPlacementId != null &&
                Remote() is { } other && Matches(other, owner) && guest.SceneObjects.Any(x => x.SharedPlacementId == prop.SharedPlacementId),
                "both builders received the original gate and moon");
            var confirmed = owner.Clone();
            SaveBoth("confirmed", confirmed);
            var part = guest.SceneAssemblyParts(owner).First(x => owner.PartTracks!.ContainsKey(x.Id));
            guest.SelectSceneObject(owner.Id);
            guest.SelectScenePart(part);

            proxy?.HoldClientWrites(true);
            var changed = Edit("合建的白狼门", 4.25f);
            SaveBoth("before-send", confirmed);
            if (proxy != null)
            {
                Until(() => proxy.HeldClientWrites > 0, "guest's outgoing WebSocket bytes are held");
                SaveBoth("write-held", confirmed);
                proxy.HoldClientWrites(false);
            }
            Check(TimelineController.SamePartTracks(owner.PartTracks, changed.PartTracks),
                "saving during an interruption preserves the builder's pending edit");
            Until(() => Remote() is { } other && Matches(other, changed) && owner.Name == changed.Name,
                "the accepted name, original layout and part edit reach both editors");
            SaveBoth("accepted", changed);

            Edit("暂停前的草稿", 6.25f);
            b.SetObjectSharing(owner.Id, false);
            Until(() => Matches(owner, changed) && Remote() is { } kept && host.IsRetainedRoomSceneObject(kept) &&
                b.Snapshot.SharedObjects?.Any(row => row.Id == owner.Id && row.Paused && !row.Published) == true,
                "pausing sharing retains the last accepted gate for both builders");
            SaveBoth("paused", changed);
            b.SetObjectSharing(owner.Id, true);
            Until(() => Remote() is { } restored && host.IsLiveSceneMirror(restored) && Matches(restored, changed) &&
                b.Snapshot.SharedObjects?.Any(row => row.Id == owner.Id && row.Published) == true,
                "resuming sharing reuses the saved gate on both sides");

            int held = proxy?.HeldClientWrites ?? 0;
            proxy?.HoldClientWrites(true);
            Edit("稿件中的门", 7.5f);
            if (proxy != null)
            {
                Until(() => proxy.HeldClientWrites > held, "a second guest edit is held before transport loss");
                proxy.Disconnect();
                proxy.HoldClientWrites(false);
                Until(() => !b.Snapshot.HasRoom && !b.Snapshot.Busy, "guest connection expired");
            }
            else
            {
                b.Leave();
                Until(() => !b.Snapshot.HasRoom && !b.Snapshot.Busy, "guest left the public room before submitting the draft");
            }
            Check(a.Snapshot.HasRoom && Matches(owner, changed), "offline builder retains the last confirmed layout in the editor");
            SaveBoth("departed", changed);
            a.Leave();
            Until(() => !a.Snapshot.HasRoom && !a.Snapshot.Busy, "host closed the room");
            SaveBoth("closed", changed);
        }
        finally { b.ShutdownOnFramework(); a.ShutdownOnFramework(); }

        SceneObjectEntry? Remote() => host.SceneObjects.FirstOrDefault(row => row.SharedPlacementId == owner.SharedPlacementId);

        SceneObjectEntry Edit(string name, float time)
        {
            guest.RenameSceneObject(owner, name);
            guest.SetDirectorCurrentTime(time, evaluate: false);
            var frame = guest.ScenePartEditorFrame().Clone();
            var value = frame.Value;
            value.Position = new(time, -time, time * 2);
            frame.Value = value;
            guest.PreviewScenePart(frame);
            guest.AddScenePartKey();
            var last = owner.ModelParts![^1];
            owner.ModelParts[^1] = last with { Scale = last.Scale + new Vector3(.25f) };
            if (!owner.DisabledTracks.Remove(TimelineController.ScenePartLane))
                owner.DisabledTracks.Add(TimelineController.ScenePartLane);
            var expected = owner.Clone();
            expected.Name = name;
            return expected;
        }

        void SaveBoth(string phase, SceneObjectEntry expected)
        {
            foreach (var (editor, side) in new[] { (host, "host"), (guest, "guest") })
            {
                string path = Path.Combine(directory, phase + "-" + side + ".gaaa");
                editor.SceneProjectPath = path;
                editor.SaveSceneProject();
                using var reopened = new TestGame { ModelsReady = true }.CreateEditor();
                reopened.LoadSceneProject(path, SceneProjectSections.All);
                var saved = reopened.SceneObjects.Single(x => x.SharedPlacementId == owner.SharedPlacementId);
                Check(Matches(saved, expected), $"{phase} {side} reopened gate matches the confirmed name, placements, part keys and track setting" +
                    $" [name={saved.Name}, part keys={saved.PartKeys.Count()}, enabled={!saved.DisabledTracks.Contains(TimelineController.ScenePartLane)}]");
                Check(reopened.SceneObjects.Count == 2 && reopened.SceneObjects.Any(x => x.SharedPlacementId == prop.SharedPlacementId &&
                    x.Name == moon.Name && x.Path == moon.Path) &&
                    (editor != guest || saved.Keys.Any(k => k.Id == rootKey.Id && k.Time == rootKey.Time)),
                    $"{phase} {side} preserves both builders' objects and the owner's separate root animation");
            }
        }

        void Until(Func<bool> done, string label)
        {
            var elapsed = Stopwatch.StartNew();
            while (!done())
            {
                a.Advance("bg/assembly-qa/fixture.lvb", _ => false);
                b.Advance("bg/assembly-qa/fixture.lvb", _ => false);
                if (elapsed.Elapsed.TotalSeconds > 45) throw new TimeoutException(label + ": " + a.Snapshot.Status + " / " + b.Snapshot.Status);
                Thread.Sleep(10);
            }
            Console.WriteLine("PASS " + label);
        }
    }

    private static bool Matches(SceneObjectEntry actual, SceneObjectEntry expected) =>
        actual.Name == expected.Name && actual.Path == expected.Path && actual.ModelParts.AsSpan().SequenceEqual(expected.ModelParts) &&
        TimelineController.SamePartTracks(actual.PartTracks, expected.PartTracks) &&
        actual.DisabledTracks.Contains(TimelineController.ScenePartLane) == expected.DisabledTracks.Contains(TimelineController.ScenePartLane);

    private static void Check(bool result, string label)
    {
        if (!result) throw new InvalidDataException(label);
        Console.WriteLine("PASS " + label);
    }
}
