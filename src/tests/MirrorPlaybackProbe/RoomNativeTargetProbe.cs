using System.Diagnostics;
using System.Numerics;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

internal static class RoomNativeTargetProbe
{
    private sealed class WorldProbe : IWorldDriver
    {
        internal WorldKeyframe? Current;
        public string Status => "";
        public bool TryRead(out WorldKeyframe frame) { frame = new(); return false; }
        public bool TryApply(WorldKeyframe frame) { Current = WorldTimeline.CloneKey(frame); return true; }
        public void Reset() => Current = null;
        public void Update() { }
        public void Dispose() { }
    }

    internal static void Run(Uri? loopback)
    {
        const string layout = "qa/native-targets.lvb";
        const string variable = "AAA_MIRROR_LOOPBACK_TEST";
        bool embedded = typeof(AaaMirrorRuntime).Assembly.GetManifestResourceInfo("AAA.MirrorRelayEndpoint") != null;
        if ((loopback == null) != embedded || loopback is { IsLoopback: false })
            throw new InvalidOperationException("Use a matching public build or an isolated loopback relay.");
        var a = new TestGame { ModelsReady = true, NetworkFixture = true };
        var b = new TestGame { ModelsReady = true, NetworkFixture = true, SpawnIdBase = 450 };
        var hostWorld = new WorldProbe();
        var guestWorld = new WorldProbe();
        using var hostEditor = a.CreateEditor(useLiveVfx: true, world: hostWorld);
        using var guestEditor = b.CreateEditor(useLiveVfx: true, world: guestWorld);
        var vfx = new NativeActorVfxCapture();
        a.LiveVfx!.NativeObserver = binding => vfx.Observe((nint)binding.GameObjectId);
        a.AttachScene(hostEditor);
        b.AttachScene(guestEditor);
        var hostPlayer = Native(a, 81, "Host player", "Player");
        a.LiveVfx.NativeTargetLookup = address => address == (nint)hostPlayer.GameObjectId ? hostPlayer : null;
        var guestPlayer = Native(b, 82, "Guest player", "Player");
        var liveHostRow = hostEditor.AddActorWorkspaceEntry(hostPlayer);
        ActorBinding? liveHost = hostPlayer;
        string? hostLayout = layout, guestLayout = layout;
        var npc = Native(a, 201, "Merchant", "EventNpc");
        var monster = Native(a, 202, "Monster", "BattleNpc");
        hostEditor.ReadNativeKindFixture = binding => binding.GameObjectId == monster.GameObjectId
            ? MirrorNativeActorKind.Hostile : binding.ObjectKind == "Player" ? MirrorNativeActorKind.Player : MirrorNativeActorKind.Npc;
        var thirdPlayer = Native(a, 203, "Other player", "Player");
        var dummy = Native(a, 204, "木人", "BattleNpc");
        ActorBinding? selected = null;
        AaaMirrorRuntime host, guest;
        string? previousEndpoint = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, loopback?.AbsoluteUri);
            host = new(hostEditor, TestGame.CreateLog(), () => "Host", id => id == 42,
                localPlayer: () => liveHost, selectedGameTarget: () => selected);
            guest = new(guestEditor, TestGame.CreateLog(), () => "Guest", id => id == 42,
                localPlayer: () => guestPlayer);
        }
        finally { Environment.SetEnvironmentVariable(variable, previousEndpoint); }

        try
        {
            host.Create();
            Wait(() => host.Snapshot.Invitation != null, "host opened room");
            guest.Join(host.Snapshot.Invitation!);
            Wait(() => hostEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == guestPlayer.Name) &&
                       guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == hostPlayer.Name),
                "both sides see the other local player");
            Wait(() => guest.Snapshot.Roster.Members.FirstOrDefault(member => member.Id == Guid.Empty) is { } owner &&
                guest.MemberDisplayName(owner) == hostPlayer.Name, "host label uses the native player name instead of the synthetic Host identity");

            hostEditor.ManualWorld.ApplyWeather = true;
            hostEditor.ManualWorld.WeatherId = 2;
            hostEditor.PreviewWeather();
            guestEditor.ManualWorld.ApplyTime = true;
            guestEditor.ManualWorld.DayOfMonth = 17;
            guestEditor.ManualWorld.SetSecondOfDay(39456);
            guestEditor.PreviewWorldTime();
            Wait(() => hostWorld.Current is { ApplyWeather: true, WeatherId: 2, ApplyTime: true, DayOfMonth: 17, SecondOfDay: 39456 } &&
                guestWorld.Current is { ApplyWeather: true, WeatherId: 2, ApplyTime: true, DayOfMonth: 17, SecondOfDay: 39456 },
                "both clients apply independent live weather and time edits to the same scene");
            hostEditor.ManualWorld.ApplyWeather = false;
            hostEditor.PreviewWeather();
            Wait(() => guestWorld.Current is { ApplyWeather: false, ApplyTime: true, SecondOfDay: 39456 },
                "releasing shared weather leaves the independent time channel active");
            var environment = new WorldEnvironment(10, new(Vector3.One, new(.7f), new(.3f), 1, .2f) { Unknown1 = .75f })
            {
                Clouds = new(0, 30, new(.4f), new(.2f), 1, .6f),
                Water = new(1, 2, 3, 4), IndoorBrightness = .5f, IndoorSsao = true
            };
            hostEditor.RecordEnvironmentKeyframe(environment);
            var environmentKey = hostEditor.WorldTimeline.Keyframes.Single(key => key.IsEnvironmentLane);
            hostEditor.PreviewEnvironmentKey(environmentKey.Id);
            Wait(() => guestWorld.Current?.Environment == environment, "one environment frame includes sky, clouds, light, water and housing");
            hostEditor.RecordEnvironmentKeyframe(new());
            Wait(() => guestWorld.Current?.Environment is { HasOverrides: false },
                "turning off environment overrides propagates without clearing the other user's clock");

            foreach (var target in new[] { npc, monster, thirdPlayer })
            {
                selected = target;
                Wait(() => host.Snapshot.LocalActors?.Any(actor => actor.Name == target.Name && actor.Published) == true &&
                           guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == target.Name),
                    $"{target.ObjectKind} selected in the game appears in the sharing list and peer scene");
            }
            Wait(() => guest.Snapshot.Roster.Roles.Any(role => role.Name == npc.Name &&
                guest.ReadNativeRoleLabel(role.Id)?.Kind == MirrorNativeActorKind.Npc) &&
                guest.Snapshot.Roster.Roles.Any(role => role.Name == monster.Name &&
                guest.ReadNativeRoleLabel(role.Id)?.Kind == MirrorNativeActorKind.Hostile) &&
                guest.Snapshot.Roster.Roles.Any(role => role.Name == hostPlayer.Name &&
                guest.ReadNativeRoleLabel(role.Id)?.Kind == MirrorNativeActorKind.Player),
                "original player, NPC and enemy classifications survive room replica creation");

            selected = dummy;
            hostEditor.AddActorWorkspaceEntry(dummy);
            for (var i = 0; i < 80; i++) { Tick(); Thread.Sleep(8); }
            if (host.Snapshot.LocalActors?.Any(actor => actor.Name == dummy.Name) == true ||
                guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == dummy.Name))
                throw new InvalidOperationException("Training dummy must not be a room source.");
            Console.WriteLine("PASS training dummy is excluded when targeted and when added to the actor workspace");
            selected = null;
            var addedNpc = hostEditor.AddActorWorkspaceEntry(npc);
            for (var i = 0; i < 180; i++) { Tick(); Thread.Sleep(8); }
            if (addedNpc == null || host.Snapshot.LocalActors?.Length != 3 ||
                host.Snapshot.Roster.Roles.Count(role => role.Name == npc.Name) != 1 ||
                guestEditor.ActorWorkspaceEntries.Count(actor => actor.DisplayName == npc.Name) != 1)
                throw new InvalidOperationException("Reselecting or adding a published target must retain its one room identity.");
            var importedMonster = guestEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == monster.Name);
            if (guest.ReadRootEditState(importedMonster) != null)
                throw new InvalidOperationException("A real selected model must be a read-only source.");
            Console.WriteLine("PASS selection is deduplicated and does not grant control of the live native actor");
            var sameName = Native(a, 205, monster.Name, "BattleNpc");
            selected = sameName;
            Wait(() => guest.Snapshot.Roster.Roles.Count(role => role.Name == monster.Name) == 2 &&
                guestEditor.ActorWorkspaceEntries.Count(actor => actor.DisplayName == monster.Name) == 2 &&
                guest.Snapshot.Roster.Roles.Where(role => role.Name == monster.Name)
                    .Select(role => guest.ReadNativeRoleLabel(role.Id)?.Number).Distinct().Count() == 2,
                "same-name source actors retain separate room IDs and replicas");

            var mirror = guestEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == hostPlayer.Name);
            if (mirror.Binding.Name != hostPlayer.Name)
                throw new InvalidOperationException("Replica was not named from the source actor's native display name.");
            var peer = hostEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == guestPlayer.Name);
            hostEditor.SelectActorWorkspaceEntry(liveHostRow.Id);
            if (!hostEditor.FollowGeneratedModel(liveHostRow.Id, peer.Id))
                throw new InvalidOperationException("Couldn't set the guest as the live gaze target through the director.");
            Wait(() => b.Gazes.TryGetValue(mirror.Binding.GameObjectId, out var applied) &&
                       applied.HeadNativeTargetId == guestPlayer.GameObjectId && applied.HeadEnabled,
                "remote head, eye and torso gaze resolves to the real local player with self mirror off");
            var gaze = b.Gazes[mirror.Binding.GameObjectId];
            if (gaze.EyesNativeTargetId != guestPlayer.GameObjectId || gaze.TorsoNativeTargetId != guestPlayer.GameObjectId)
                throw new InvalidOperationException("Gaze dropped a linked channel.");
            var worldPoint = new Vector3(6, 2, -4);
            if (!hostEditor.TryApplyLiveGaze(new ActorGazePose
                {
                    Channels = 7, TorsoEnabled = true, HeadEnabled = true, EyesEnabled = true,
                    TorsoNativeMode = 3, HeadNativeMode = 3, EyesNativeMode = 3,
                    TorsoTarget = worldPoint, HeadTarget = worldPoint, EyesTarget = worldPoint
                })) throw new InvalidOperationException("Could not submit live gaze vectors.");
            Wait(() => b.Gazes.TryGetValue(mirror.Binding.GameObjectId, out var applied) &&
                applied.HeadNativeMode == 3 && applied.HeadTarget == worldPoint && applied.EyesTarget == worldPoint &&
                applied.TorsoTarget == worldPoint, "live head, eyes and torso coordinates reach the peer without timeline playback");
            guestEditor.SelectActorWorkspaceEntry(mirror.Id);
            if (!guestEditor.TryReadLiveGaze(out var displayed) || displayed.HeadTarget != worldPoint ||
                displayed.EyesTarget != worldPoint || displayed.TorsoTarget != worldPoint)
                throw new InvalidOperationException("Actor panel failed to read the received live pose for the selected mirror.");
            Console.WriteLine("PASS selected mirror's gaze panel reads all three received live channels");
            Vector3 independentHead = new(12, 3, -6);
            a.Gazes[hostPlayer.GameObjectId] = new()
            {
                Channels = 2, HeadEnabled = true, HeadNativeMode = 3, HeadTarget = independentHead
            };
            Wait(() => b.Gazes.TryGetValue(mirror.Binding.GameObjectId, out var applied) &&
                applied.Channels == 2 && applied.HeadTarget == independentHead,
                "a live head channel uploads independently when torso and eyes give no sample");
            a.Gazes[hostPlayer.GameObjectId] = LookingAt(monster.GameObjectId);
            Wait(() => b.Gazes.TryGetValue(mirror.Binding.GameObjectId, out var applied) &&
                       applied.HeadNativeTargetId == importedMonster.Binding.GameObjectId,
                "gaze to a selected monster resolves to the recipient's corresponding mirror");

            const string nativeEffect = "vfx/fixture/boss_independent.avfx";
            Wait(() => vfx.Observes((nint)monster.GameObjectId), "shared battle NPC has a native VFX observer");
            vfx.Created((nint)9001, (nint)monster.GameObjectId, (nint)hostPlayer.GameObjectId, nativeEffect);
            Wait(() => b.VfxPreviewIds.ContainsKey((nativeEffect, importedMonster.Binding.GameObjectId)),
                "native VFX without an animation ID reaches the guest's copied actor and starts playback");
            string effectId = b.VfxPreviewIds[(nativeEffect, importedMonster.Binding.GameObjectId)];
            if (b.VfxNativeTargets.GetValueOrDefault(effectId) != mirror.Binding.GameObjectId ||
                mirror.Binding.GameObjectId == hostPlayer.GameObjectId)
                throw new InvalidOperationException("Single-target VFX did not use the target role's local replica ID.");
            Console.WriteLine("PASS single-target VFX resolves to the recipient replica's different ID");
            const string missingTargetEffect = "vfx/fixture/vanished_target.avfx";
            vfx.Created((nint)9002, (nint)monster.GameObjectId, (nint)8599, missingTargetEffect);
            for (int i = 0; i < 80; i++) { Tick(); Thread.Sleep(8); }
            if (b.VfxPreviewIds.Keys.Any(key => key.Item1 == missingTargetEffect))
                throw new InvalidOperationException("A vanished target redirected its effect to another actor.");
            Console.WriteLine("PASS missing native effect target does not retarget the caster");
            vfx.Destroyed((nint)9001);
            Wait(() => !b.SceneFrames.ContainsKey(effectId), "native VFX end releases the matching remote effect");
            const string impact = "vfx/fixture/received_impact.avfx";
            vfx.Created((nint)9003, (nint)8599, (nint)monster.GameObjectId, impact);
            vfx.Destroyed((nint)9003);
            Wait(() => b.VfxPreviewIds.ContainsKey((impact, importedMonster.Binding.GameObjectId)),
                "fast recipient-only impact is presented even when its caster is not shared and start/stop are already queued");
            hostEditor.NativeRoomSourcePresentFixture = binding => binding.GameObjectId != monster.GameObjectId &&
                (binding.GameObjectId != hostPlayer.GameObjectId || ReferenceEquals(liveHost, hostPlayer));
            Wait(() => !guestEditor.ActorWorkspaceEntries.Contains(importedMonster) &&
                b.Deletions.Contains(importedMonster.Binding.GameObjectId) &&
                guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == sameName.Name),
                "despawn removes only the exact enemy replica and leaves the same-name actor");

            a.Mounts[hostPlayer.GameObjectId] = 4;
            Wait(() => b.Mounts.GetValueOrDefault(mirror.Binding.GameObjectId) == 4, "mount appears on opponent mirror");
            a.MountFrames[hostPlayer.GameObjectId] = new(4, 42, .75f);
            Wait(() => b.MountFrames.GetValueOrDefault(mirror.Binding.GameObjectId) == new ActorMountFrame(4, 42, .75f),
                "mount animation and speed update without resummoning the mount");
            a.Mounts[hostPlayer.GameObjectId] = 5;
            Wait(() => b.Mounts.GetValueOrDefault(mirror.Binding.GameObjectId) == 5, "mount can switch while publishing the same actor");
            a.Mounts[hostPlayer.GameObjectId] = 0;
            Wait(() => b.Mounts.GetValueOrDefault(mirror.Binding.GameObjectId) == 0, "dismount clears opponent mirror");
            if (b.MountWrites.Count(write => write == (mirror.Binding.GameObjectId, (ushort)4)) != 1)
                throw new InvalidOperationException("Repeated native mount creation during held state.");

            a.OwnForNetworkTest(84);
            a.Roots[84] = new(14, 2, 3);
            a.Rotations[84] = .1f;
            var extra = hostEditor.AddActorWorkspaceEntry(new() { Name = "Delete live unit", ObjectIndex = 84, GameObjectId = 84 });
            Wait(() => guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == "Delete live unit"), "spawned unit shared");
            if (guest.Snapshot.Roster.Roles.Any(role => role.Name == extra.DisplayName && guest.ReadNativeRoleLabel(role.Id) != null))
                throw new InvalidOperationException("AAA-owned virtual actor unexpectedly has a native role ID label.");
            Console.WriteLine("PASS AAA-owned virtual actor does not receive a native ID label");
            var extraMirror = guestEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == "Delete live unit");
            if (!hostEditor.TryRemoveActorWorkspaceEntry(extra.Id)) throw new InvalidOperationException("Could not delete hosted unit.");
            Wait(() => !guestEditor.ActorWorkspaceEntries.Contains(extraMirror) && b.Deletions.Contains(extraMirror.Binding.GameObjectId),
                "explicitly deleted unit disappears on the guest");

            var hostProp = hostEditor.AddSceneObject(SceneObjectKind.Model, "bg/fixture/house.mdl", displayName: "Delete live house")!;
            Wait(() => guestEditor.SceneObjects.Any(row => row.Name == hostProp.Name), "placed model shared to guest");
            hostEditor.RemoveSceneObject(hostProp.Id);
            Wait(() => !guestEditor.SceneObjects.Any(row => row.Name == hostProp.Name), "explicitly deleted model disappears on the guest");
            var guestProp = guestEditor.AddSceneObject(SceneObjectKind.Furniture, "bg/fixture/door.sgb", displayName: "Keep live door")!;
            Wait(() => hostEditor.SceneObjects.Any(row => row.Name == guestProp.Name), "placed furniture shared to host");

            var originalRole = host.Snapshot.PlayerRole ?? throw new InvalidOperationException("No published player role.");
            var originalLabel = guest.ReadNativeRoleLabel(originalRole);
            liveHost = null;
            hostLayout = guestLayout = null;
            b.LoseNativeActorForScene(mirror.Binding.GameObjectId);
            for (var i = 0; i < 15; i++) Tick();
            liveHost = Native(a, 91, hostPlayer.Name, hostPlayer.ObjectKind);
            hostLayout = guestLayout = "qa/teleport-destination.lvb";
            var nextRoot = new Vector3(61, 3, -8);
            a.Roots[liveHost.GameObjectId] = nextRoot;
            Wait(() => guestEditor.ActorWorkspaceEntries.Where(actor => actor.DisplayName == hostPlayer.Name).ToArray() is [var returned] &&
                returned != mirror && b.Roots.TryGetValue(returned.Binding.GameObjectId, out var applied) && applied == nextRoot,
                "after teleport the remapped source streams its new position to a recreated replica");
            if (host.Snapshot.PlayerRole != originalRole || b.Deletions.Contains(mirror.Binding.GameObjectId))
                throw new InvalidOperationException("Teleport changed the room identity or tried to delete an expired native object.");
            if (originalLabel == null || guest.ReadNativeRoleLabel(originalRole) != originalLabel)
                throw new InvalidOperationException("Native role display ID changed when the replica was recreated.");
            Console.WriteLine("PASS teleport preserves the room role and discards the stale editor row without native deletion");

            guest.Leave();
            Wait(() => !guest.Snapshot.HasRoom && hostEditor.SceneObjects.Any(row =>
                    row.Name == guestProp.Name && hostEditor.IsRetainedRoomSceneObject(row)),
                "a guest leaving preserves their furniture on the host");
        }
        finally
        {
            guest.ShutdownOnFramework();
            host.ShutdownOnFramework();
            Task.WhenAll(guest.ShutdownCompletion, host.ShutdownCompletion).Wait(TimeSpan.FromSeconds(12));
        }

        void Tick()
        {
            host.Advance(hostLayout, _ => false);
            guest.Advance(guestLayout, _ => false);
        }

        void Wait(Func<bool> success, string message)
        {
            var timer = Stopwatch.StartNew();
            while (!success())
            {
                Tick();
                if (timer.Elapsed.TotalSeconds > 22)
                    throw new TimeoutException($"{message}. Host {host.Snapshot.Status}, guest {guest.Snapshot.Status}");
                Thread.Sleep(8);
            }
            Console.WriteLine("PASS " + message);
        }
    }

    private static ActorBinding Native(TestGame game, ushort id, string name, string kind)
    {
        game.NativeSources.Add(id);
        game.Roots[id] = new(id % 50, 2, 3);
        game.Rotations[id] = .1f;
        return new() { ObjectIndex = id, GameObjectId = id, Name = name, ObjectKind = kind };
    }

    private static ActorGazePose LookingAt(ulong id) => new()
    {
        Channels = 7, TorsoEnabled = true, HeadEnabled = true, EyesEnabled = true,
        TorsoNativeMode = 1, HeadNativeMode = 1, EyesNativeMode = 1,
        TorsoNativeTargetId = id, HeadNativeTargetId = id, EyesNativeTargetId = id
    };
}
