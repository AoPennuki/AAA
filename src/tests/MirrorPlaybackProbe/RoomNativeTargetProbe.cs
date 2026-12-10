using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dalamud.Plugin.Services;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Game;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using SceneObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;

internal static class RoomNativeTargetProbe
{
    private sealed class WorldProbe : IWorldDriver
    {
        internal WorldKeyframe? Current;
        internal WorldKeyframe? Native;
        public string Status => "";
        public bool TryRead(out WorldKeyframe frame)
        {
            frame = Native is { } native ? WorldTimeline.CloneKey(native) : new();
            return Native != null;
        }
        public bool TryApply(WorldKeyframe frame) { Current = WorldTimeline.CloneKey(frame); return true; }
        public void Reset() => Current = null;
        public void Update() { }
        public void Dispose() { }
    }

    internal static void RunDefaultDuty(Uri loopback, bool currentAreaOnly = false)
    {
        if (!loopback.IsLoopback) throw new ArgumentException("The regression requires a local relay.");
        const string city = "layout-v2:9C10000700000059:1:0:0";
        const string originalDuty = "layout-v2:9C10000500000058:1:0:12";
        const string visitedDuty = "layout-v2:9C10000500000058:1:0:0";
        const string wrongStage = "layout-v2:9C10000500000058:1:1:0";
        var a = new TestGame { ModelsReady = true, NetworkFixture = true };
        var b = new TestGame { ModelsReady = true, NetworkFixture = true, SpawnIdBase = 850 };
        var hostWorld = new WorldProbe();
        var guestWorld = new WorldProbe();
        using var hostEditor = a.CreateEditor(world: hostWorld, useLiveVfx: true);
        using var guestEditor = b.CreateEditor(world: guestWorld, useLiveVfx: true);
        int captureOverflow = 0;
        var capture = new NativeActorVfxCapture(count => captureOverflow += count);
        a.LiveVfx!.NativeObserver = actor => capture.Observe((nint)actor.GameObjectId);
        a.AttachScene(hostEditor);
        b.AttachScene(guestEditor);
        var hostPlayer = Native(a, 81, "Default host", "Pc");
        var guestPlayer = Native(b, 82, "Default guest", "Pc");
        var boss = Native(a, 83, "Default duty boss", "BattleNpc");
        a.LiveVfx.NativeTargetLookup = address => address == 81 ? hostPlayer : address == 83 ? boss : null;
        hostEditor.ReadNativeKindFixture = binding => binding.GameObjectId == boss.GameObjectId
            ? MirrorNativeActorKind.Hostile : MirrorNativeActorKind.Player;
        bool bossAlive = true;
        hostEditor.ReadDutyRoomActorsFixture = () => [boss];
        hostEditor.NativeRoomSourcePresentFixture = binding => binding.GameObjectId != boss.GameObjectId || bossAlive;
        hostEditor.ReadDutyPlayerWorldFixture = _ => 1001;
        guestEditor.ReadDutyPlayerWorldFixture = _ => 1001;
        var host = new AaaMirrorRuntime(hostEditor, TestGame.CreateLog(), () => hostPlayer.Name, id => id is 42 or 52 or 53 or 54,
            localPlayer: () => hostPlayer, fixtureRelay: loopback);
        var guest = new AaaMirrorRuntime(guestEditor, TestGame.CreateLog(), () => guestPlayer.Name, id => id is 42 or 52 or 53 or 54,
            localPlayer: () => guestPlayer, fixtureRelay: loopback);
        string hostLayout = city, guestLayout = city;
        RoomAreaOffer? followed = null;
        MirrorDutyScene? duty = null;
        bool showSceneEffect = true, nativeModelPresent = false;
        var nativeModel = new NativeSceneModel(new(1, 202, 3), "bg/fixture/native.mdl",
            new(41, 2, 3), Quaternion.Identity, Vector3.One, true);
        VerifyRecordedSceneModel(nativeModel);
        NativeSceneModel[] nativeModels = [];
        host.ReadPublishedSceneModels = _ => nativeModels;
        var renderModels = new RoomNativeSceneModels(b.SceneDriver, _ => true);
        host.ReadPublishedSceneVfx = _ => new(1, [], showSceneEffect ? [DutySchedulerVfx[0]] : [], []);
        host.CaptureDutyEffects = (scene, visit) => new(visit, scene.Content, 0, [], [])
        {
            WorldVfx = [], SchedulerVfx = showSceneEffect ? [DutySchedulerVfx[0]] : []
        };
        guest.RequestRoomDutyFilter = request =>
        {
            if (request.HasValue) throw new InvalidOperationException("The normal room entered duty projection.");
        };
        var effects = new RoomDutyVfxPlayback(b.SceneDriver, scheduler: true);
        guest.ApplyRoomDutyVfx = (local, snapshot) =>
        {
            long now = Environment.TickCount64;
            effects.Update(local == null ? 0 : 1, snapshot, [], now);
            var known = new HashSet<NativeSceneModelKey>();
            if (nativeModelPresent) known.Add(nativeModel.Key);
            renderModels.Apply(snapshot?.Effects.Visit, snapshot?.Effects.SceneModels,
                local == null ? null : new(1, known, [], new HashSet<(ushort, uint)>()), now);
        };
        try
        {
            host.Create();
            Wait(() => host.Snapshot.Invitation != null, "create");
            guest.Join(host.Snapshot.Invitation!);
            Wait(() => HasBrioReplica(guestEditor, hostPlayer.Name) && HasBrioReplica(hostEditor, guestPlayer.Name),
                "normal area is bidirectional");
            Wait(() => b.SceneFrames.Count == 1, "default room plays ordinary-area scheduler VFX");
            var ambient = new WorldKeyframe { WeatherId = 7, DayOfMonth = 3 };
            ambient.SetSecondOfDay(19320);
            hostWorld.Native = ambient;
            var initialEnvironment = new WorldEnvironment(SkyTextureId: 386);
            hostEditor.ReadExternalEnvironment = () => initialEnvironment;
            hostLayout = originalDuty;
            guestLayout = wrongStage;
            duty = currentAreaOnly ? null : new(88, 12, 1);
            Wait(() => guest.Snapshot.AreaOffer is { Layout: originalDuty }, "host advertises duty as an ordinary area");
            Wait(() => b.SceneFrames.Count == 0 && !HasBrioReplica(guestEditor, hostPlayer.Name),
                "different phase releases both the old actor and scene VFX");
            if (currentAreaOnly)
            {
                guestLayout = "layout-v2:9C10000500000058:1:0:13";
                for (int frame = 0; frame < 90; ++frame)
                {
                    Tick();
                    if (HasBrioReplica(guestEditor, hostPlayer.Name) || HasBrioReplica(guestEditor, boss.Name) ||
                        b.SceneFrames.Count != 0) throw new InvalidOperationException("The current-area room rendered a conflicting layout.");
                    Thread.Sleep(10);
                }
                Console.WriteLine("PASS conflicting nonzero content IDs stay separate");
                guestLayout = visitedDuty;
            }
            else
            {
                followed = guest.Snapshot.AreaOffer;
                if (followed?.MatchLoadedLayout(wrongStage) != null ||
                    followed?.MatchLoadedLayout("layout-v2:9C10000500000058:1:0:13") != null)
                    throw new InvalidOperationException("Conflicting phase or content was accepted.");
                guestLayout = visitedDuty;
            }
            Wait(() => HasBrioReplica(guestEditor, boss.Name) &&
                hostEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == guestPlayer.Name) &&
                b.SceneFrames.Count == 1, "the same WSS room receives boss and VFX once the scopes match");
            if (currentAreaOnly)
            {
                Wait(() => guestWorld.Current is { WeatherId: 7, ApplyTime: true, DayOfMonth: 3 } world &&
                    world.SecondOfDay >= 19320 && world.Environment == initialEnvironment,
                    "first HY arrival takes ambient weather, time and sky from the host");
                ambient.WeatherId = 8;
                Wait(() => guestWorld.Current?.WeatherId == 8, "native weather changes reach the guest without an editor action");
            }
            var hostRoot = new Vector3(22, 2, 3);
            var guestRoot = new Vector3(26, 3, 4);
            var bossRoot = new Vector3(31, 4, 5);
            a.Roots[81] = hostRoot;
            b.Roots[82] = guestRoot;
            a.Roots[83] = bossRoot;
            a.SourceMotion = new(52, .1f, true, 1);
            a.FiniteNativeClips.Add(53);
            a.TimelineStances[boss.GameObjectId] = new(0, false);
            a.SourceMotionByActor[boss.GameObjectId] = new(53, .1f, true, 1);
            b.SourceMotion = new(54, .1f, true, 1);
            Wait(() => At(guestEditor, b, hostPlayer.Name, hostRoot, 52) &&
                At(guestEditor, b, boss.Name, bossRoot, 53) &&
                At(hostEditor, a, guestPlayer.Name, guestRoot, 54),
                "default duty playback applies live roots and animation in both directions");

            var receivedPlayer = guestEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == hostPlayer.Name);
            var receivedBoss = guestEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == boss.Name);
            if (guestEditor.ReadRoomActorFrame(receivedBoss)?.NativeAnimationDetection != true ||
                b.ActionCues.Count(cue => cue.Actor == receivedBoss.Binding.GameObjectId && cue.Action == 53) != 1)
                throw new InvalidOperationException("The room must select the detection lane and start the boss one-shot exactly once.");
            a.SourceMotionByActor[boss.GameObjectId] = new(54, .2f, true, 1);
            Wait(() => guestEditor.ReadRoomActorFrame(receivedBoss)?.Animation.Any(clip => clip.Slot == 0 &&
                    clip.ActionTimelineId == 54) == true &&
                At(guestEditor, b, boss.Name, bossRoot, 54) && At(guestEditor, b, hostPlayer.Name, hostRoot, 52),
                "live monster animation changes reach the selected mirror's read-only state and playback independently");
            if (b.ActionCues.Any(cue => cue.Actor == receivedBoss.Binding.GameObjectId && cue.Action == 54))
                throw new InvalidOperationException("The observed boss loop was dispatched as a one-shot.");
            Console.WriteLine("PASS the ordinary WSS room starts the detected boss action once and switches to persistent playback for a loop");
            ulong mirrorId = receivedBoss.Binding.GameObjectId;
            int beforeStance = b.StartedAnimations.GetValueOrDefault(mirrorId);
            var armed = new TimelineStance(1, true);
            a.TimelineStances[boss.GameObjectId] = armed;
            Wait(() => b.TimelineStances.GetValueOrDefault(mirrorId) == armed &&
                b.AppliedActions.GetValueOrDefault(mirrorId) == 54 &&
                b.StartedAnimations.GetValueOrDefault(mirrorId) == beforeStance + 1,
                "an unchanged animation ID gets one stance refresh on the receiver");
            for (int i = 0; i < 8; i++) Tick();
            if (b.StartedAnimations.GetValueOrDefault(mirrorId) != beforeStance + 1)
                throw new InvalidOperationException("An unchanged stance restarted the base animation again.");
            var localBoss = hostEditor.AddActorWorkspaceEntry(boss);
            hostEditor.SelectActorWorkspaceEntry(localBoss.Id);
            ushort savedManualId = hostEditor.ManualActorAnimationFrame.ActionTimelineId;
            hostEditor.UpdateSelectedActorLiveAnimation(loading: false);
            if (hostEditor.ReadSelectedActorLiveAnimation(0) != 54 ||
                hostEditor.ManualActorAnimationFrame.ActionTimelineId != savedManualId)
                throw new InvalidOperationException("The animation inspector changed the manual field or missed the selected native slot.");
            hostEditor.UpdateSelectedActorLiveAnimation(loading: true);
            if (hostEditor.ReadSelectedActorLiveAnimation(0) != null)
                throw new InvalidOperationException("The animation inspector kept a slot during area transition.");
            hostEditor.TryRemoveActorWorkspaceEntry(localBoss.Id);
            Console.WriteLine("PASS the local live ID follows the selected slot, preserves manual input and clears during loading");
            const string impact = "vfx/fixture/impact.avfx";
            Wait(() => capture.Observes(83), "the shared boss has an actor VFX observer");
            capture.Created(1901, 83, 81, impact);
            string? impactId = null;
            Wait(() => b.VfxPreviewIds.TryGetValue((impact, receivedBoss.Binding.GameObjectId), out impactId) &&
                b.VfxNativeTargets.GetValueOrDefault(impactId) == receivedPlayer.Binding.GameObjectId,
                "target impact follows the recipient's local replica ID");
            capture.Destroyed(1901);
            Wait(() => !b.SceneFrames.ContainsKey(impactId!), "target impact ends without removing the actor");

            showSceneEffect = false;
            Wait(() => b.SceneFrames.Count == 0, "native scene VFX end removes the owned visual");
            nativeModels = [nativeModel];
            Wait(() => b.SceneFrames.Values.Any(frame => frame.Value.Position == nativeModel.Position),
                "a native model part reaches the renderer through the default scene snapshot");
            var moved = nativeModel with { Position = nativeModel.Position + Vector3.UnitX, Scale = new(2, 1, 1) };
            nativeModels = [moved];
            Wait(() => b.SceneFrames.Values.Any(frame => frame.Value.Position == moved.Position && frame.Value.Scale == moved.Scale),
                "subsequent native position and scale reuse the visual copy");
            nativeModelPresent = true;
            Wait(() => b.SceneFrames.Count == 0, "when the original part loads, the room copy is removed");
            nativeModelPresent = false;
            nativeModels = [moved with { Visible = false }];
            for (int i = 0; i < 80; ++i) { Tick(); Thread.Sleep(10); }
            if (b.SceneFrames.Count != 0) throw new InvalidOperationException("A hidden placement was created.");
            Console.WriteLine("PASS hidden native model does not create a visual copy");

            var prop = hostEditor.AddSceneObject(SceneObjectKind.Model, "bg/fixture/duty.mdl", displayName: "Default duty prop")
                ?? throw new InvalidOperationException("Could not add the duty fixture prop.");
            Wait(() => guestEditor.SceneObjects.Any(item => item.Name == "Default duty prop"),
                "default room shares an authored prop in the same duty layout");

            const string sustained = "vfx/fixture/sustained.avfx";
            capture.Created(1910, 81, 81, sustained);
            string? sustainedId = null;
            Wait(() => b.VfxPreviewIds.TryGetValue((sustained, receivedPlayer.Binding.GameObjectId), out sustainedId) &&
                b.SceneFrames.ContainsKey(sustainedId), "sustained VFX is active before the burst");
            for (int effect = 1; effect <= 700; effect++)
            {
                capture.Created(effect, 81, 81, "vfx/burst.avfx");
                capture.Destroyed(effect);
            }
            capture.Destroyed(1910);
            Vector3 afterBurst = hostRoot + new Vector3(5, 0, 0);
            a.Roots[81] = afterBurst;
            Wait(() => captureOverflow > 0 && At(guestEditor, b, hostPlayer.Name, afterBurst, 52),
                "VFX overflow is reported and updated motion still arrives");
            Wait(() => !b.SceneFrames.ContainsKey(sustainedId!), "burst does not leave the completed sustained VFX behind");
            a.Roots[81] = afterBurst + new Vector3(1, 0, 0);
            Wait(() => At(guestEditor, b, hostPlayer.Name, a.Roots[81], 52),
                "movement continues while the relay drains remaining cues");
            if (currentAreaOnly)
            {
                var phaseActor = Native(a, 84, "New phase BNpc", "BattleNpc");
                bool phaseVisible = true, phaseAlive = true;
                hostEditor.NativeRoomVisibilityFixture = binding => binding.GameObjectId != phaseActor.GameObjectId || phaseVisible;
                hostEditor.NativeRoomSourcePresentFixture = binding => binding.GameObjectId == boss.GameObjectId ? bossAlive :
                    binding.GameObjectId != phaseActor.GameObjectId || phaseAlive;
                a.ModelReadbacks[phaseActor.GameObjectId] = null;
                a.SourceMotionByActor[phaseActor.GameObjectId] = new(54, .2f, true, 1);
                hostEditor.AddActorWorkspaceEntry(phaseActor);
                for (int i = 0; i < 23; i++) { Tick(); Thread.Sleep(10); }
                if (HasBrioReplica(guestEditor, phaseActor.Name))
                    throw new InvalidOperationException("The room published a BNpc before its model loaded.");
                a.ModelReadbacks[phaseActor.GameObjectId] = new ActorModelReadback(17, (nint)1000);
                var phaseMirror = default(TimelineActorEntity);
                Wait(() => (phaseMirror = guestEditor.ActorWorkspaceEntries.SingleOrDefault(actor => actor.DisplayName == phaseActor.Name)) != null &&
                    b.AppliedModel.GetValueOrDefault(phaseMirror.Binding.GameObjectId) == 17 &&
                    b.AppliedVisibility.GetValueOrDefault(phaseMirror.Binding.GameObjectId),
                    "a new phase actor appears automatically once its model loads");
                ulong phaseMirrorId = phaseMirror!.Binding.GameObjectId;
                int spawnsBeforeModel = b.Spawns;
                int writesBeforeModel = b.AppearanceWrites;
                a.ModelReadbacks[phaseActor.GameObjectId] = new ActorModelReadback(0, (nint)1100);
                Wait(() => b.AppliedModel.GetValueOrDefault(phaseMirrorId, -1) == 0 &&
                    b.AppliedVisibility.GetValueOrDefault(phaseMirrorId),
                    "a loaded model ID change to zero is applied to the existing visible mirror");
                for (int i = 0; i < 15; i++) { Tick(); Thread.Sleep(10); }
                if (b.Spawns != spawnsBeforeModel || b.AppearanceWrites != writesBeforeModel + 1)
                    throw new InvalidOperationException("A model change allocated a second mirror or reapplied repeatedly.");
                guestEditor.SelectActorWorkspaceEntry(phaseMirror.Id);
                guestEditor.UpdateSelectedActorModel(loading: false);
                if (guestEditor.ReadSelectedActorModelId(phaseMirror) != 0)
                    throw new InvalidOperationException("The selected mirror inspector must show the new model ID zero.");
                a.ModelReadbacks[phaseActor.GameObjectId] = null;
                phaseVisible = false;
                Wait(() => !b.AppliedVisibility.GetValueOrDefault(phaseMirrorId),
                    "a hidden phase actor is hidden on the receiving client even after its model unloads");

                Wait(() => guest.Snapshot.ActorAreas?.Any(area => area.Position == a.Roots[81]) == true,
                    "the travel destination resolves the latest role position");
                bossAlive = false;
                Wait(() => !HasBrioReplica(guestEditor, boss.Name) && HasBrioReplica(guestEditor, hostPlayer.Name),
                    "a retired hostile disappears from the ordinary room without affecting players");
                phaseAlive = false;
                hostLayout = guestLayout = city;
                Wait(() => !guest.Snapshot.Roster.Roles.Any(role => role.Name == phaseActor.Name)
                    && !HasBrioReplica(guestEditor, phaseActor.Name) && HasBrioReplica(guestEditor, hostPlayer.Name),
                    "a vanished BNpc is withdrawn even when the layout changed at phase exit");
            }
        }
        finally
        {
            guest.Leave();
            host.Leave();
            for (int i = 0; i < 20; i++) { Tick(); Thread.Sleep(5); }
        }

        if (currentAreaOnly) VerifyHeadlessTravel(loopback);

        static bool At(TimelineRecorder.Recording.TimelineController editor, TestGame game,
            string name, Vector3 position, ushort action) => editor.ActorWorkspaceEntries.Any(actor =>
            actor.DisplayName == name && game.Roots.TryGetValue(actor.Binding.GameObjectId, out var root) &&
            Vector3.Distance(root, position) < .01f && game.AppliedActions.GetValueOrDefault(actor.Binding.GameObjectId) == action);

        void Tick()
        {
            host.Advance(hostLayout, _ => false, duty: duty);
            guest.Advance(guestLayout, _ => false, followedArea: followed);
        }
        void Wait(Func<bool> done, string stage)
        {
            var timeout = Stopwatch.StartNew();
            while (!done())
            {
                if (timeout.Elapsed.TotalSeconds > 15) throw new TimeoutException(stage);
                Tick();
                Thread.Sleep(10);
            }
            Console.WriteLine("PASS " + stage);
        }
    }

    private static void VerifyHeadlessTravel(Uri loopback)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        using var host = MirrorPublisher.ConnectRoomAsync(loopback, deadline.Token).GetAwaiter().GetResult();
        const string layout = "layout-v2:9C10000500000058:1:0:0";
        var a = new TestGame { ModelsReady = true, NetworkFixture = true };
        var b = new TestGame { ModelsReady = true, NetworkFixture = true, SpawnIdBase = 1100 };
        using var editorA = a.CreateEditor();
        using var editorB = b.CreateEditor();
        var aPlayer = Native(a, 91, "Headless member A", "Pc");
        var bPlayer = Native(b, 92, "Headless member B", "Pc");
        var roomA = new AaaMirrorRuntime(editorA, TestGame.CreateLog(), () => aPlayer.Name,
            localPlayer: () => aPlayer, fixtureRelay: loopback);
        var roomB = new AaaMirrorRuntime(editorB, TestGame.CreateLog(), () => bPlayer.Name,
            localPlayer: () => bPlayer, fixtureRelay: loopback);
        a.Roots[91] = new(12, 2, 24);
        b.Roots[92] = new(19, 3, 27);
        a.SourceMotion = b.SourceMotion = new(52, .1f, true, 1);
        var invitation = host.RoomAccess!.Member.OpenNetworkRoomAsync(deadline.Token).GetAwaiter().GetResult();
        roomA.Join(invitation.DisplayCode);
        roomB.Join(invitation.DisplayCode);
        try
        {
            WaitFor(() => roomA.Snapshot.AreaOffer == null && roomB.Snapshot.AreaOffer == null &&
                roomA.Snapshot.ActorAreas?.Any(area => area.Position == b.Roots[92]) == true &&
                roomB.Snapshot.ActorAreas?.Any(area => area.Position == a.Roots[91]) == true,
                "headless room resolves both peers by role without a host actor");
            a.Roots[91] += Vector3.UnitZ * 5;
            WaitFor(() => roomB.Snapshot.ActorAreas?.Any(area => area.Position == a.Roots[91]) == true,
                "headless travel destinations track live position changes");
            roomA.Leave();
            WaitFor(() => roomB.Snapshot.ActorAreas?.Length == 0, "the departed headless member stops being a travel target");
        }
        finally
        {
            roomA.ShutdownOnFramework();
            roomB.ShutdownOnFramework();
        }

        void WaitFor(Func<bool> condition, string label)
        {
            while (!condition())
            {
                if (deadline.IsCancellationRequested)
                    throw new TimeoutException(label + ": " + Diagnostic(roomA) + " / " + Diagnostic(roomB));
                roomA.Advance(layout, _ => false);
                roomB.Advance(layout, _ => false);
                Thread.Sleep(10);
            }
            Console.WriteLine("PASS " + label);
        }

        static string Diagnostic(AaaMirrorRuntime runtime) =>
            $"{runtime.Snapshot.Status}, players={runtime.Snapshot.Roster.Members.Length}, roles={runtime.Snapshot.Roster.Roles.Length}, " +
            $"host={runtime.Snapshot.AreaOffer.HasValue}, positions={string.Join(", ", runtime.Snapshot.ActorAreas?.Select(x => x.Position.ToString()) ?? [])}";
    }

    private static void VerifyRecordedSceneModel(NativeSceneModel native)
    {
        var take = new TimelineRecorder.Recording.SceneVfxTake(0, workspace: false);
        AddFrame(0);
        AddFrame(1, native);
        var moved = native with { Position = native.Position + Vector3.UnitZ, Visible = false };
        AddFrame(2, moved);
        AddFrame(3);
        var clip = take.Finish().Single();
        if (clip.Kind != SceneObjectKind.Model || clip.Path != native.Path || clip.Cues is not
            [{ Start: true, Time: 1 }, { Start: false, Time: 3 }] ||
            clip.Sample(2).Value.Position != moved.Position || clip.Sample(2).Visible)
            throw new InvalidOperationException("The native recording lost model identity, transform, visibility or lifecycle.");
        Console.WriteLine("PASS scene recording retains native model creation, transform, visibility and removal");

        void AddFrame(float time, params NativeSceneModel[] samples)
        {
            take.Time = time;
            var models = samples.ToDictionary(sample => sample.Key);
            take.Observe(new(1, [], [], []) { Models = new(1, models.Keys.ToHashSet(), models, new HashSet<(ushort, uint)>()) });
        }
    }

    internal static void Run(Uri? loopback, bool verifyNativeRouting = false, bool requireNativeCarrier = false,
        bool dutyOnly = false, bool environmentAndGazeOnly = false)
    {
        if (dutyOnly) VerifyProjectionTargetability();
        const string layout = "layout-v2:9C10000500000058:1:0:12";
        bool embedded = typeof(AaaMirrorRuntime).Assembly.GetManifestResourceInfo("AAA.MirrorRelayEndpoint") != null;
        if (loopback is { IsLoopback: false } || loopback == null && !embedded)
            throw new InvalidOperationException("Use a matching public build or an isolated loopback relay.");
        var a = new TestGame { ModelsReady = true, NetworkFixture = true };
        var b = new TestGame { ModelsReady = true, NetworkFixture = true, SpawnIdBase = 450 };
        var c = new TestGame { ModelsReady = true, NetworkFixture = true, SpawnIdBase = 650 };
        var hostWorld = new WorldProbe();
        var guestWorld = new WorldProbe();
        using var hostEditor = a.CreateEditor(useLiveVfx: true, world: hostWorld);
        using var guestEditor = b.CreateEditor(useLiveVfx: true, world: guestWorld);
        using var partyEditor = c.CreateEditor();
        if (requireNativeCarrier)
        {
            var framework = DispatchProxy.Create<IFramework, TestGame.GameProxy>();
            ((TestGame.GameProxy)framework).Call = (method, _) => method.Name == "get_IsInFrameworkUpdateThread";
            guestEditor.LocalRoomEntities = new(null!, null!, null!, framework, null!, TestGame.CreateLog(), null!);
            guestEditor.LocalRoomEntities.EnableRemotePresentation(null!);
        }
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
            ? MirrorNativeActorKind.Hostile : binding.ObjectKind is "Pc" or "Player" ? MirrorNativeActorKind.Player : MirrorNativeActorKind.Npc;
        var thirdPlayer = Native(a, 203, "Other player", "Pc");
        var partyPlayer = Native(c, 63, thirdPlayer.Name, "Pc", thirdPlayer.EntityId);
        var dummy = Native(a, 204, "木人", "BattleNpc");
        MirrorDutyScene? hostDuty = null, guestDuty = null;
        var loadedHost = new List<ActorBinding> { npc, monster, thirdPlayer, dummy };
        var loadedGuest = new List<ActorBinding>();
        hostEditor.ReadDutyPlayerWorldFixture = _ => 1001;
        guestEditor.ReadDutyPlayerWorldFixture = binding => binding.ObjectIndex == 347 ? 1002u : 1001u;
        partyEditor.ReadDutyPlayerWorldFixture = _ => 1001;
        c.AttachScene(partyEditor);
        hostEditor.ReadDutyRoomActorsFixture = () => loadedHost;
        guestEditor.ReadDutyRoomActorsFixture = () => loadedGuest;
        var host = new AaaMirrorRuntime(hostEditor, TestGame.CreateLog(), () => "Host", id => id is 42 or 44,
            localPlayer: () => liveHost, fixtureRelay: loopback);
        var guest = new AaaMirrorRuntime(guestEditor, TestGame.CreateLog(), () => "Guest", id => id == 42,
            localPlayer: () => guestPlayer, fixtureRelay: loopback);
        var party = dutyOnly || environmentAndGazeOnly
            ? new AaaMirrorRuntime(partyEditor, TestGame.CreateLog(), () => thirdPlayer.Name, id => id == 42,
                localPlayer: () => partyPlayer, fixtureRelay: loopback)
            : null;

        ushort effectState = 1;
        var observedPhase = new AaaDutyPhase(77, 529, []);
        bool sendMechanisms = true, allowReceivedWeather = true;
        AaaDutyLayerSelection? structural = null;
        AaaHostDutyEffects? receivedPhase = null;
        AaaHostDutyEffects? receivedEffects = null;
        int guestCaptured = 0;
        long pulseStart = long.MaxValue;
        if (dutyOnly)
        {
            host.AllowLegacyDutyProjection = true;
            VerifyDutyEffectProjection();
            VerifyDutyWorldVfx();
            VerifyDutyPhaseProjection();
            VerifyStructuralEvidence();
            VerifyDutyFilterFollow();
            host.CaptureDutyEffects = (scene, visit) => (sendMechanisms
                ? new AaaDutyEffects(visit, scene.Content, 520, [150, 250], [effectState, 0])
                : new AaaDutyEffects(visit, scene.Content, 0, [], [])) with
                {
                    Phase = observedPhase, LayerSelection = structural, WorldVfx = DutyWorldVfx,
                    SchedulerVfx = DutySchedulerVfx, SchedulerPulses = RecentPulse(pulseStart)
                };
            guest.CaptureDutyEffects = (scene, visit) =>
            {
                ++guestCaptured;
                return new(visit, scene.Content, 520, [150, 250], [99, 0]);
            };
            guest.ApplyRoomDutyEffects = (_, effects) => receivedEffects = effects;
            guest.ApplyRoomDutyPhase = (_, phase, allowWeather) =>
            {
                receivedPhase = phase;
                allowReceivedWeather = allowWeather;
            };
        }
        try
        {
            host.Create();
            Wait(() => host.Snapshot.Invitation != null, "host opened room");
            guest.Join(host.Snapshot.Invitation!);
            if (requireNativeCarrier)
            {
                Wait(() => guest.Snapshot.HasRoom && guest.Snapshot.Receive?.WaitReason?.Contains("原生创建或移动入口") == true,
                    "native reception starts automatically and reports unavailable SDK entry points");
                var authored = hostEditor.SpawnVirtualActor() ?? throw new InvalidOperationException("Could not create authored actor.");
                a.Roots[authored.Binding.GameObjectId] = new Vector3(2, 1, 3);
                a.Rotations[authored.Binding.GameObjectId] = .1f;
                Wait(() => guest.Snapshot.Roster.Roles.Any(role => role.Name == authored.DisplayName),
                    "the remote room contains the authored actor's role");
                for (var i = 0; i < 100; i++) { Tick(); Thread.Sleep(8); }
                if (guestEditor.ActorWorkspaceEntries.Any(actor =>
                    actor.DisplayName == hostPlayer.Name || actor.DisplayName == authored.DisplayName))
                    throw new InvalidOperationException("A remote role fell back to Brio without native entry points.");
                Console.WriteLine("PASS remote player and authored roles both remain unbound without native entry points");
                guest.SetPreview(true, MirrorRootDisplay.Default);
                Wait(() => HasBrioReplica(guestEditor, guestPlayer.Name),
                    "own preview still uses Brio when the remote native backend cannot attach");
                guest.SetPreview(false, MirrorRootDisplay.Default);
                Wait(() => !HasBrioReplica(guestEditor, guestPlayer.Name),
                    "own preview still releases its Brio actor");
                return;
            }
            if (verifyNativeRouting)
            {
                Wait(() => HasBrioReplica(guestEditor, hostPlayer.Name) && HasBrioReplica(hostEditor, guestPlayer.Name),
                    "both players receive Brio mirrors when no native backend is installed");
                var virtualActor = hostEditor.SpawnVirtualActor() ?? throw new InvalidOperationException("Could not create Brio reference.");
                a.Roots[virtualActor.Binding.GameObjectId] = new Vector3(2, 1, 3);
                a.Rotations[virtualActor.Binding.GameObjectId] = .1f;
                Wait(() => HasBrioReplica(guestEditor, virtualActor.DisplayName) && HasBrioReplica(guestEditor, hostPlayer.Name),
                    "AAA-created and native-source mirrors coexist in the same room");
                host.SetPreview(true, MirrorRootDisplay.Default);
                Wait(() => HasBrioReplica(hostEditor, hostPlayer.Name) && HasBrioReplica(hostEditor, guestPlayer.Name),
                    "own preview appears alongside the guest mirror over the same relay");
                host.SetPreview(false, MirrorRootDisplay.Default);
                Wait(() => !HasBrioReplica(hostEditor, hostPlayer.Name) && HasBrioReplica(hostEditor, guestPlayer.Name),
                    "stopping own preview leaves the peer mirror active");
                return;
            }
            Wait(() => hostEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == guestPlayer.Name) &&
                       guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == hostPlayer.Name),
                "both sides see the other local player");
            if (dutyOnly) Console.WriteLine($"Negotiated extended duty capacity: {host.Snapshot.Roster.ExtendedDutyActors}");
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

            var clouds = new CloudSettings(0, 66, new(1, .75f, .5f), new(.6f, .7f, .8f), .866f, 1.32f);
            var fog = new FogSettings(new(.25f, .5f, .75f, .8f), 250, 12, .75f, .5f);
            WorldEnvironment? hostVisuals = new WorldEnvironment(386) { Clouds = clouds };
            WorldEnvironment? guestVisuals = null;
            hostEditor.ReadExternalEnvironment = () => hostVisuals;
            guestEditor.ReadExternalEnvironment = () => guestVisuals;
            Wait(() => guestWorld.Current?.Environment == hostVisuals,
                "host skybox and all cloud values reach the guest renderer input");
            guestVisuals = new WorldEnvironment { Fog = fog };
            Wait(() => hostWorld.Current?.Environment?.Fog == fog && guestWorld.Current?.Environment?.Clouds == clouds,
                "guest fog reaches the host without displacing the host's cloud edit");
            hostVisuals = hostVisuals with { SkyTextureId = 258, Clouds = null };
            Wait(() => guestWorld.Current?.Environment is { SkyTextureId: 258, Clouds: null } &&
                hostWorld.Current?.Environment?.Fog == fog, "releasing cloud overrides does not drop sky or guest fog");
            hostVisuals = guestVisuals = null;
            Wait(() => hostWorld.Current is { Environment: null, ApplyTime: true } &&
                guestWorld.Current is { Environment: null, ApplyTime: true },
                "both environment editors release their overrides without releasing room time");

            if (environmentAndGazeOnly)
            {
                VerifyRoomWorldPlayback();
                var guestMirror = hostEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == guestPlayer.Name);
                var hostMirror = guestEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == hostPlayer.Name);
                a.AttachHeadRotationFixture(hostEditor);
                b.AttachHeadRotationFixture(guestEditor);
                a.LiveHeadRotations[hostPlayer.GameObjectId] = Quaternion.CreateFromYawPitchRoll(.55f, .1f, 0);
                b.LiveHeadRotations[guestPlayer.GameObjectId] = Quaternion.CreateFromYawPitchRoll(-.62f, .05f, 0);
                var hostPoint = new Vector3(3, 4, 5);
                var guestPoint = new Vector3(12, 13, 14);
                a.Gazes[hostPlayer.GameObjectId] = Parameters(hostPoint, hostPoint, hostPoint);
                b.Gazes[guestPlayer.GameObjectId] = Parameters(guestPoint, guestPoint, guestPoint);
                Wait(() => Matches(b, hostMirror.Binding.GameObjectId, a.Gazes[hostPlayer.GameObjectId]) &&
                    Matches(a, guestMirror.Binding.GameObjectId, b.Gazes[guestPlayer.GameObjectId]),
                    "both peers receive all three linked actor parameters while bone head values are present");
                b.Gazes[guestPlayer.GameObjectId] = Parameters(guestPoint, new(21, 22, 23), new(15, 16, 17));
                Wait(() => Matches(a, guestMirror.Binding.GameObjectId, b.Gazes[guestPlayer.GameObjectId]),
                    "an independent guest Head or Eyes edit does not displace the Torso parameter");
                a.Gazes[hostPlayer.GameObjectId] = new ActorGazePose { Channels = 7 };
                Wait(() => !b.Gazes.TryGetValue(hostMirror.Binding.GameObjectId, out var cleared) ||
                    !cleared.TorsoEnabled && !cleared.HeadEnabled && !cleared.EyesEnabled,
                    "clearing the host parameters releases the three channels");
                if (a.ReceivedHeadPose.Length != 0 || b.ReceivedHeadPose.Length != 0 ||
                    guestEditor.ReadRoomActorFrame(hostMirror)?.Bones.Count > 0 ||
                    hostEditor.ReadRoomActorFrame(guestMirror)?.Bones.Count > 0)
                    throw new InvalidOperationException("Live actor gaze sent or applied a bone-head rotation.");
                party!.Join(host.Snapshot.Invitation!);
                Wait(() => partyEditor.ActorWorkspaceEntries.Count >= 2, "third member receives both room actors");
                var thirdHost = partyEditor.ActorWorkspaceEntries.Single(row => row.DisplayName == hostPlayer.Name);
                var hostMember = host.Snapshot.MemberId;
                var guestMember = guest.Snapshot.MemberId;
                var thirdMember = party.Snapshot.MemberId;
                if (!host.IsPeerPlayer(guest.Snapshot.PlayerRole!.Value, guestMember))
                    throw new InvalidOperationException("The shared actor row did not identify the guest player.");
                host.SetOwnRoomAlias("房主镜像别名");
                Wait(() => hostMirror.DisplayName == "房主镜像别名" && thirdHost.DisplayName == "房主镜像别名" &&
                    host.Snapshot.MemberId == hostMember && hostEditor.LocalMirrorPlayerSource?.Binding.Name == hostPlayer.Name,
                    "a player publishes their own display alias without changing any room or game identity");
                host.SetOwnRoomAlias("");
                Wait(() => hostMirror.DisplayName == hostPlayer.Name && thirdHost.DisplayName == hostPlayer.Name,
                    "clearing the published alias restores the game display name");

                guest.TogglePeerHostility(hostMember);
                Wait(() => host.IsPeerHostile(guestMember) && guest.IsPeerMarkedHostile(hostMember) &&
                    guest.IsPeerHostile(hostMember) && !party.IsPeerHostile(hostMember) && !party.IsPeerHostile(guestMember) &&
                    !host.IsPeerHostile(thirdMember) && !guest.IsPeerHostile(thirdMember),
                    "a guest can mark another player and only that pair sees red names");
                host.TogglePeerHostility(guestMember);
                Wait(() => host.IsPeerMarkedHostile(guestMember), "host can also set a personal mark");
                guest.TogglePeerHostility(hostMember);
                Wait(() => !guest.IsPeerMarkedHostile(hostMember) && guest.IsPeerHostile(hostMember),
                    "clearing a personal mark preserves a mark made by the other player");
                host.TogglePeerHostility(guestMember);
                Wait(() => !host.IsPeerHostile(guestMember) && !guest.IsPeerHostile(hostMember),
                    "clearing both marks removes the bilateral color");

                guest.Leave();
                Wait(() => !guest.Snapshot.HasRoom, "guest releases the network room");
                return;


            }

            for (int i = 0; i < 100; i++) { Tick(); Thread.Sleep(8); }
            if (guest.Snapshot.Roster.Roles.Any(role => loadedHost.Any(actor => actor.Name == role.Name)))
                throw new InvalidOperationException("Outside a duty the environment cannot be automatically published.");
            Console.WriteLine("PASS discovered environment is ignored outside a duty");

            hostDuty = new MirrorDutyScene(88, 12, 101);
            guestDuty = new MirrorDutyScene(88, 12, 202);
            host.SetAutoRemoveDespawnedActors(false);
            guest.SetAutoRemoveDespawnedActors(false);
            var localHost = Native(b, 344, hostPlayer.Name, "Player", hostPlayer.EntityId);
            var localNpc = Native(b, 345, npc.Name, npc.ObjectKind, npc.EntityId, npc.DataId);
            var guestOnly = Native(b, 346, "Guest-only enemy", "BattleNpc");
            var wrongWorldPlayer = Native(b, 347, thirdPlayer.Name, "Pc", thirdPlayer.EntityId);
            loadedGuest.AddRange([localHost, localNpc, guestOnly, wrongWorldPlayer]);
            var existingHost = guestEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == hostPlayer.Name);
            Wait(() => !guestEditor.ActorWorkspaceEntries.Contains(existingHost) &&
                       guest.Snapshot.Roster.Roles.Any(role => role.Name == npc.Name) &&
                       guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == monster.Name),
                "host discovers the duty; matching game player keeps its original model and a missing NPC gets a replica");
            if (guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == npc.Name) ||
                host.Snapshot.Roster.Roles.Any(role => role.Name == guestOnly.Name))
                throw new InvalidOperationException("Native duplicates or non-host environment sources were published.");
            Console.WriteLine("PASS no NPC replica over a matching native actor and no guest environment publisher");
            Wait(() => guestEditor.ActorWorkspaceEntries.Count(actor => actor.DisplayName == thirdPlayer.Name) == 1 &&
                guest.Snapshot.Roster.Roles.Any(role => role.Name == thirdPlayer.Name && role.Owner == Guid.Empty),
                "host publishes a loaded duty player despite a same-name, same-ID actor from a different world");
            loadedGuest.Remove(wrongWorldPlayer);
            var realPartyOnGuest = Native(b, 348, "Different display name", "Pc", thirdPlayer.EntityId);
            loadedGuest.Add(realPartyOnGuest);
            Wait(() => guestEditor.ActorWorkspaceEntries.All(actor => actor.DisplayName != thirdPlayer.Name),
                "native duty player with exact entity and world suppresses the corresponding mirror");
            loadedGuest.Remove(realPartyOnGuest);
            Wait(() => guestEditor.ActorWorkspaceEntries.Count(actor => actor.DisplayName == thirdPlayer.Name) == 1,
                "a duty player mirror returns when the local native match disappears");
            if (party != null)
            {
                if (partyEditor.ActorWorkspaceEntries.Count != 0) throw new InvalidOperationException("Unexpected initial party fixture.");
                party.Join(host.Snapshot.Invitation!);
                bool doubled = false;
                Wait(() =>
                {
                    int replicas = guestEditor.ActorWorkspaceEntries.Count(actor => actor.DisplayName == thirdPlayer.Name);
                    doubled |= replicas > 1;
                    return party.Snapshot.PlayerRole is { } ownRole &&
                        guest.Snapshot.Roster.Roles.Where(role => role.Name == thirdPlayer.Name).ToArray() is [var direct] &&
                        direct.Id == ownRole && direct.Owner == party.Snapshot.MemberId && replicas == 1;
                }, "the player's direct AAA feed replaces host observation");
                if (doubled) throw new InvalidOperationException("The handoff created two duty performers.");
                Console.WriteLine("PASS the room handoff never presents two replicas");
                party.Leave();
                Wait(() => !party.Snapshot.HasRoom &&
                    guest.Snapshot.Roster.Roles.Where(role => role.Name == thirdPlayer.Name).ToArray() is [var observed] &&
                    observed.Owner == Guid.Empty &&
                    guestEditor.ActorWorkspaceEntries.Where(actor => actor.DisplayName == thirdPlayer.Name)
                        .ToArray() is [var replica] && replica.MirrorAssignment?.RoleId == observed.Id,
                    "host resumes duty observation after the direct publisher leaves");
            }
            if (dutyOnly && guest.Snapshot.Roster.ExtendedDutyActors)
            {
                int available = TransportSocket.ExtendedDutyActorRecords - 3;
                var wave = Enumerable.Range(0, available + 1)
                    .Select(i => Native(a, (ushort)(800 + i), $"Duty wave {i}", "BattleNpc")).ToArray();
                loadedHost.AddRange(wave);
                Wait(() => guest.Snapshot.Roster.ExtendedDutyActors &&
                    guestEditor.ActorWorkspaceEntries.Count(actor => actor.DisplayName.StartsWith("Duty wave ", StringComparison.Ordinal)) == available,
                    $"host automatically shares {available} enemies alongside three existing duty actors");
                var activeWave = wave.Take(available).ToArray();
                var sampleTime = Stopwatch.StartNew();
                AaaMirrorRuntime.NetworkDiagnosticsFrame? firstTraffic = null;
                long firstPlayerAccepted = 0;
                while (sampleTime.ElapsedMilliseconds < 2400)
                {
                    foreach (var enemy in activeWave) a.Roots[enemy.GameObjectId] += new Vector3(.03f, 0, 0);
                    a.Roots[hostPlayer.GameObjectId] += new Vector3(.03f, 0, 0);
                    host.WatchNetworkDiagnostics();
                    Tick();
                    if (firstTraffic == null && sampleTime.ElapsedMilliseconds >= 650)
                    {
                        firstTraffic = host.NetworkDiagnostics;
                        firstPlayerAccepted = host.ReadPlayerLiveCounts().Accepted;
                    }
                    Thread.Sleep(8);
                }
                var lastTraffic = host.NetworkDiagnostics ?? throw new InvalidOperationException("Missing room diagnostics.");
                if (firstTraffic == null || lastTraffic.LocalTickMs <= firstTraffic.LocalTickMs)
                    throw new InvalidOperationException("Missing crowded room sampling window.");
                double seconds = (lastTraffic.LocalTickMs - firstTraffic.LocalTickMs) / 1000d;
                double sentRate = (lastTraffic.Publisher.Sent - firstTraffic.Publisher.Sent) / seconds;
                double playerRate = (host.ReadPlayerLiveCounts().Accepted - firstPlayerAccepted) /
                    ((sampleTime.ElapsedMilliseconds - 650) / 1000d);
                Console.WriteLine($"METRICS crowded host sends/s={sentRate:F1}; host player accepted snapshots/s={playerRate:F1}");
                if (sentRate is < 100 or > 350 || playerRate is < 14 or > 25)
                    throw new InvalidOperationException("Crowded send budget or primary actor rate drifted.");
                Console.WriteLine("PASS crowded publisher keeps host player cadence and stays below the relay message budget");
                Wait(() => activeWave.All(enemy =>
                    guestEditor.ActorWorkspaceEntries.SingleOrDefault(actor => actor.DisplayName == enemy.Name) is { } replica &&
                    Vector3.Distance(b.Roots.GetValueOrDefault(replica.Binding.GameObjectId), a.Roots[enemy.GameObjectId]) < .02f),
                    $"all {available} remote enemies reach the final state after moving under the shared budget");
                var finalEnemy = wave[^1];
                loadedHost.Remove(wave[0]);
                Wait(() => guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == finalEnemy.Name) &&
                    guestEditor.ActorWorkspaceEntries.All(actor => actor.DisplayName != wave[0].Name),
                    "despawn releases one duty slot for the next already loaded enemy");
                foreach (var enemy in wave) loadedHost.Remove(enemy);
                Wait(() => guestEditor.ActorWorkspaceEntries.All(actor => !actor.DisplayName.StartsWith("Duty wave ", StringComparison.Ordinal)),
                    "retiring the entire wave only removes its transient duty replicas");
            }
            else if (dutyOnly)
            {
                Console.WriteLine("NOT RUN the relay did not negotiate the extended duty actor capacity");
            }

            if (dutyOnly)
            {
                Wait(() => receivedEffects?.Effects.States is [1, 0],
                    "buffered host mechanism state arrives while its existing native actor suppresses the replica");
                if (guestCaptured != 0 || receivedEffects?.Effects.Group != 520)
                    throw new InvalidOperationException("Non-host duty source was allowed to replace the host state.");
                effectState = 4;
                Wait(() => receivedEffects?.Effects.States is [4, 0],
                    "next mechanism state is received without respawning the host");
                observedPhase = new(78, 530, []);
                Wait(() => receivedPhase?.Effects.Phase is { Weather: 78, TerritoryBgm: 530 } && allowReceivedWeather,
                    "changed native weather and soundtrack reach the presenter on the buffered source clock");
                guestEditor.ManualWorld.ApplyWeather = true;
                guestEditor.ManualWorld.WeatherId = 3;
                guestEditor.PreviewWeather();
                Wait(() => !allowReceivedWeather && receivedPhase?.Effects.Phase is { Weather: 78, TerritoryBgm: 530 },
                    "the viewer's explicit weather takes precedence while the phase remains available");
                guestEditor.ManualWorld.ApplyWeather = false;
                guestEditor.PreviewWeather();
                Wait(() => allowReceivedWeather, "releasing explicit weather returns control to the observed phase");
                structural = new(210046);
                CheckLateJoin(loopback, host.Snapshot.Invitation!, Tick, hostPlayer.Name, monster.Name,
                    a.Roots[hostPlayer.GameObjectId], next => structural = new(next),
                    () => pulseStart = Environment.TickCount64 + 90, hostEditor, a, hostWorld, host.SetHostSpectatorsHidden);
                structural = null;
                sendMechanisms = false;
                observedPhase = new(79, 533, []);
                Wait(() => receivedPhase?.Effects is { Group: 0, States: [], Phase: { Weather: 79, TerritoryBgm: 533 } },
                    "a stage with no native effect table still sends its weather and music");
                sendMechanisms = true;
                observedPhase = new(77, 529, []);
                effectState = 1;
                Wait(() => receivedEffects?.Effects is { States: [1, 0], Phase: { Weather: 77, TerritoryBgm: 529 } },
                    "the earlier mechanism and atmosphere return after another stage");
            }
            a.Roots[hostPlayer.GameObjectId] = new Vector3(17, 2, 3);
            if (b.Roots[localHost.GameObjectId] == a.Roots[hostPlayer.GameObjectId])
                throw new InvalidOperationException("Existing game player must not be a mirror output.");
            loadedGuest.Remove(localHost);
            loadedGuest.Remove(localNpc);
            Wait(() => guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == hostPlayer.Name) &&
                       guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == npc.Name),
                "when the matching native objects disappear, bind a new local mirror for each role");
            Wait(() => guest.Snapshot.Roster.Roles.Any(role => role.Name == npc.Name &&
                guest.ReadNativeRoleLabel(role.Id)?.Kind == MirrorNativeActorKind.Npc) &&
                guest.Snapshot.Roster.Roles.Any(role => role.Name == monster.Name &&
                guest.ReadNativeRoleLabel(role.Id)?.Kind == MirrorNativeActorKind.Hostile) &&
                guest.Snapshot.Roster.Roles.Any(role => role.Name == hostPlayer.Name &&
                guest.ReadNativeRoleLabel(role.Id)?.Kind == MirrorNativeActorKind.Player),
                "original player, NPC and enemy classifications survive room replica creation");

            hostEditor.AddActorWorkspaceEntry(dummy);
            for (var i = 0; i < 80; i++) { Tick(); Thread.Sleep(8); }
            if (host.Snapshot.LocalActors?.Any(actor => actor.Name == dummy.Name) == true ||
                guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == dummy.Name))
                throw new InvalidOperationException("Training dummy must not be a room source.");
            Console.WriteLine("PASS training dummy is excluded in the duty scan and in the actor workspace");
            var addedNpc = hostEditor.AddActorWorkspaceEntry(npc);
            for (var i = 0; i < 180; i++) { Tick(); Thread.Sleep(8); }
            Wait(() => host.Snapshot.LocalActors?.Any(actor => actor.Id == addedNpc.Id && actor.Published) == true &&
                guest.Snapshot.Roster.Roles.Count(role => role.Name == npc.Name) == 1 &&
                guestEditor.ActorWorkspaceEntries.Count(actor => actor.DisplayName == npc.Name) == 1,
                "explicit workspace sharing replaces the automatic source without retaining a duplicate");
            var importedMonster = guestEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == monster.Name);
            if (guest.ReadRootEditState(importedMonster) != null)
                throw new InvalidOperationException("A real selected model must be a read-only source.");
            Console.WriteLine("PASS selection is deduplicated and does not grant control of the live native actor");
            var dutyRole = host.Snapshot.Roster.Roles.Single(role => role.Name == monster.Name).Id;
            long beforePhase = guest.ReadReceivedActor(dutyRole)?.ProfileRevision
                ?? throw new InvalidOperationException("Missing initial duty frame.");
            hostLayout = guestLayout = "layout-v2:9C10000500000058:1:93:12";
            var phaseRoot = new Vector3(23, 2, 3);
            a.Roots[monster.GameObjectId] = phaseRoot;
            Wait(() => guest.ReadReceivedActor(dutyRole)?.ProfileRevision > beforePhase &&
                guestEditor.ActorWorkspaceEntries.Where(actor => actor.DisplayName == monster.Name).ToArray() is [var phaseActor] &&
                b.Roots.GetValueOrDefault(phaseActor.Binding.GameObjectId) == phaseRoot &&
                guestEditor.ActorWorkspaceEntries.Count(actor => actor.DisplayName == hostPlayer.Name) == 1,
                "a compatible layout phase change refreshes the same duty role and keeps one host carrier");
            importedMonster = guestEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == monster.Name);

            var sameName = Native(a, 205, monster.Name, "BattleNpc");
            loadedHost.Add(sameName);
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
            var worldPoint = new Vector3(6, 2, -4);
            var torsoPoint = new Vector3(7, 8, 9);
            var eyesPoint = new Vector3(21, -3, 7);
            if (!hostEditor.TryApplyLiveGaze(new ActorGazePose
                {
                    Channels = 7, TorsoEnabled = true, HeadEnabled = true, EyesEnabled = true,
                    TorsoNativeMode = 3, HeadNativeMode = 3, EyesNativeMode = 3,
                    TorsoTarget = torsoPoint, HeadTarget = worldPoint, EyesTarget = eyesPoint
                })) throw new InvalidOperationException("Could not submit live gaze vectors.");
            Wait(() => b.Gazes.TryGetValue(mirror.Binding.GameObjectId, out var applied) &&
                applied.HeadNativeMode == 3 && applied.HeadTarget == worldPoint && applied.EyesTarget == eyesPoint &&
                applied.TorsoTarget == torsoPoint, "live head, eyes and torso coordinates reach the peer without timeline playback");
            guestEditor.SelectActorWorkspaceEntry(mirror.Id);
            if (!guestEditor.TryReadLiveGaze(out var displayed) || displayed.HeadTarget != worldPoint ||
                displayed.EyesTarget != eyesPoint || displayed.TorsoTarget != torsoPoint)
                throw new InvalidOperationException("Actor panel failed to read the received live pose for the selected mirror.");
            Console.WriteLine("PASS selected mirror's gaze panel reads all three received live channels");
            foreach (var (unit, name) in new[] { (thirdPlayer, "player"), (monster, "NPC"), (peer.Binding, "mirror") })
            {
                a.Gazes[hostPlayer.GameObjectId] = Parameters(torsoPoint, worldPoint, eyesPoint);
                Wait(() => Matches(b, mirror.Binding.GameObjectId, a.Gazes[hostPlayer.GameObjectId]),
                    $"three independent XYZ values are active before the {name} object request");
                a.Gazes[hostPlayer.GameObjectId] = LookingAt(unit.GameObjectId);
                Wait(() => !b.Gazes.TryGetValue(mirror.Binding.GameObjectId, out var gaze) ||
                    !gaze.TorsoEnabled && !gaze.HeadEnabled && !gaze.EyesEnabled,
                    $"a {name} object request does not drive the mirror");
            }

            const string nativeEffect = "vfx/fixture/boss_independent.avfx";
            const string missingVfxResource = "vfx/fixture/uninstalled.avfx";
            b.MissingVfxAssets.Add(missingVfxResource);
            Wait(() => vfx.Observes((nint)monster.GameObjectId), "shared battle NPC has a native VFX observer");
            vfx.Created((nint)9010, (nint)monster.GameObjectId, (nint)hostPlayer.GameObjectId, missingVfxResource);
            vfx.Created((nint)9001, (nint)monster.GameObjectId, (nint)hostPlayer.GameObjectId, nativeEffect);
            Wait(() => b.VfxPreviewIds.ContainsKey((nativeEffect, importedMonster.Binding.GameObjectId)),
                "native VFX without an animation ID reaches the guest's copied actor and starts playback");
            string effectId = b.VfxPreviewIds[(nativeEffect, importedMonster.Binding.GameObjectId)];
            if (b.VfxNativeTargets.GetValueOrDefault(effectId) != mirror.Binding.GameObjectId ||
                mirror.Binding.GameObjectId == hostPlayer.GameObjectId)
                throw new InvalidOperationException("Single-target VFX did not use the target role's local replica ID.");
            Console.WriteLine("PASS single-target VFX resolves to the recipient replica's different ID");
            if (b.VfxPreviews.Any(preview => preview.Item1 == missingVfxResource))
                throw new InvalidOperationException("The receiver attempted to create an uninstalled asset.");
            Console.WriteLine("PASS known missing VFX is skipped without blocking a later valid effect");
            vfx.Destroyed((nint)9010);
            const string missingTargetEffect = "vfx/fixture/vanished_target.avfx";
            vfx.Created((nint)9002, (nint)monster.GameObjectId, (nint)8599, missingTargetEffect);
            for (int i = 0; i < 80; i++) { Tick(); Thread.Sleep(8); }
            if (b.VfxPreviewIds.Keys.Any(key => key.Item1 == missingTargetEffect))
                throw new InvalidOperationException("A vanished target redirected its effect to another actor.");
            Console.WriteLine("PASS missing native effect target does not retarget the caster");
            vfx.Created((nint)9011, (nint)hostPlayer.GameObjectId, (nint)hostPlayer.GameObjectId, nativeEffect);
            Wait(() => b.VfxPreviewIds.ContainsKey((nativeEffect, mirror.Binding.GameObjectId)),
                "the same VFX on another role retains its own instance");
            string secondEffectId = b.VfxPreviewIds[(nativeEffect, mirror.Binding.GameObjectId)];
            Wait(() => guestEditor.ReadRoomActorFrame(mirror)?.ActiveVfx?.Any(effect =>
                effect.Asset == nativeEffect && effect.TargetRole == null && effect.NativeSelfStartedAtMs.HasValue &&
                effect.NativeSelfStartedAtMs == effect.NativeStartedAtMs) == true &&
                guestEditor.ReadRoomActorFrame(importedMonster)?.ActiveVfx?.Any(effect =>
                    effect.Asset == nativeEffect && effect.TargetRole.HasValue && !effect.NativeSelfStartedAtMs.HasValue &&
                    effect.NativeStartedAtMs.HasValue) == true,
                "v3 carries native start time for self and linked effects without treating linked effects as self attachments");
            vfx.Destroyed((nint)9001);
            Wait(() => !b.SceneFrames.ContainsKey(effectId) && b.SceneFrames.ContainsKey(secondEffectId),
                "ending one effect leaves the same asset on the other role playing");
            vfx.Destroyed((nint)9011);
            Wait(() => !b.SceneFrames.ContainsKey(secondEffectId), "the second instance ends independently");
            const string impact = "vfx/fixture/received_impact.avfx";
            vfx.Created((nint)9003, (nint)8599, (nint)monster.GameObjectId, impact);
            vfx.Destroyed((nint)9003);
            Wait(() => b.VfxPreviewIds.ContainsKey((impact, importedMonster.Binding.GameObjectId)),
                "fast recipient-only impact is presented even when its caster is not shared and start/stop are already queued");
            const string lateImpact = "vfx/fixture/late_recipient_impact.avfx";
            const string staleImpact = "vfx/fixture/stale_recipient_impact.avfx";
            var lateRecipient = Native(a, 206, "Late impact recipient", "BattleNpc");
            var staleRecipient = Native(a, 207, "Stale impact recipient", "BattleNpc");
            a.LiveVfx.NativeTargetLookup = address => address == (nint)hostPlayer.GameObjectId ? hostPlayer :
                address == (nint)lateRecipient.GameObjectId ? lateRecipient :
                address == (nint)staleRecipient.GameObjectId ? staleRecipient : null;
            vfx.Created((nint)9004, (nint)monster.GameObjectId, (nint)lateRecipient.GameObjectId, lateImpact);
            vfx.Created((nint)9005, (nint)monster.GameObjectId, (nint)staleRecipient.GameObjectId, staleImpact);
            vfx.Destroyed((nint)9004);
            vfx.Destroyed((nint)9005);
            for (int i = 0; i < 14; i++) { Tick(); Thread.Sleep(8); }
            if (b.VfxPreviews.Any(effect => effect.Path == lateImpact))
                throw new InvalidOperationException("A hit was played before its role was available.");
            loadedHost.Add(lateRecipient);
            hostEditor.NativeRoomSourcePresentFixture = binding => !ReferenceEquals(binding, staleRecipient);
            var replacement = Native(a, 207, "Other occupant of the hit slot", "BattleNpc", entityId: 208);
            loadedHost.Add(replacement);
            Wait(() => guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == lateRecipient.Name) &&
                b.VfxPreviewIds.TryGetValue((lateImpact, importedMonster.Binding.GameObjectId), out string? id) &&
                b.VfxNativeTargets.GetValueOrDefault(id) == guestEditor.ActorWorkspaceEntries
                    .Single(actor => actor.DisplayName == lateRecipient.Name).Binding.GameObjectId,
                "an impact that already ended waits for the recipient role and uses its exact replica");
            Wait(() => guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == replacement.Name),
                "the reused game slot is bound to a different room actor");
            for (int i = 0; i < 50; i++) { Tick(); Thread.Sleep(8); }
            if (b.VfxPreviews.Any(effect => effect.Path == staleImpact))
                throw new InvalidOperationException("A queued hit on a retired actor targeted the reuse of its local ID.");
            Console.WriteLine("PASS a delayed hit cannot attach to a different source actor reusing the slot or game ID");
            loadedHost.Remove(lateRecipient);
            loadedHost.Remove(replacement);
            hostEditor.NativeRoomSourcePresentFixture = binding => binding.GameObjectId != monster.GameObjectId &&
                (binding.GameObjectId != hostPlayer.GameObjectId || ReferenceEquals(liveHost, hostPlayer));
            Wait(() => !guestEditor.ActorWorkspaceEntries.Contains(importedMonster) &&
                b.Deletions.Contains(importedMonster.Binding.GameObjectId) &&
                guestEditor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == sameName.Name),
                "despawn removes only the exact enemy replica and leaves the same-name actor");

            hostDuty = guestDuty = null;
            Wait(() => !guest.Snapshot.Roster.Roles.Any(role => role.Name == monster.Name) &&
                guestEditor.ActorWorkspaceEntries.All(actor => actor.DisplayName != monster.Name) &&
                guest.Snapshot.Roster.Roles.Any(role => role.Name == npc.Name) &&
                guestEditor.ActorWorkspaceEntries.All(actor => actor.DisplayName != thirdPlayer.Name),
                "leaving the duty releases automatic replicas despite keep-on-disconnect settings");
            var unshared = Native(a, 211, "Gaze only", "EventNpc");
            a.Gazes[hostPlayer.GameObjectId] = Parameters(torsoPoint, worldPoint, eyesPoint);
            Wait(() => Matches(b, mirror.Binding.GameObjectId, a.Gazes[hostPlayer.GameObjectId]) &&
                guest.Snapshot.Roster.Roles.All(role => role.Name != unshared.Name),
                "the receiver plays all three panel values without a corresponding object");
            if (dutyOnly)
            {
                Wait(() => receivedEffects == null && receivedPhase == null,
                    "exiting the host duty clears its buffered mechanisms and atmosphere");
                return;
            }

            a.Mounts[hostPlayer.GameObjectId] = 4;
            Wait(() => b.Mounts.GetValueOrDefault(mirror.Binding.GameObjectId) == 4, "mount appears on opponent mirror");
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
            var newMember = new AaaMirrorRuntime(partyEditor, TestGame.CreateLog(), () => "Late builder",
                localPlayer: () => partyPlayer, fixtureRelay: loopback, hasSceneResource: _ => true);
            try
            {
                var retained = hostEditor.SceneObjects.Single(row => row.Name == guestProp.Name);
                newMember.Join(host.Snapshot.Invitation!);
                Wait(() =>
                {
                    newMember.Advance(hostLayout, _ => false);
                    return partyEditor.SceneObjects.Any(row => row.SharedPlacementId == retained.SharedPlacementId &&
                        partyEditor.IsRetainedRoomSceneObject(row));
                }, "late join receives the retained placement with its original ID");
                hostEditor.RemoveSceneObject(retained.Id);
                Wait(() =>
                {
                    newMember.Advance(hostLayout, _ => false);
                    return !partyEditor.SceneObjects.Any(row => row.Name == guestProp.Name);
                }, "the host can explicitly delete the transferred furniture for a later member");
            }
            finally
            {
                newMember.ShutdownOnFramework();
                newMember.ShutdownCompletion.Wait(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            party?.ShutdownOnFramework();
            guest.ShutdownOnFramework();
            host.ShutdownOnFramework();
            Task.WhenAll(guest.ShutdownCompletion, host.ShutdownCompletion).Wait(TimeSpan.FromSeconds(12));
        }

        void VerifyRoomWorldPlayback()
        {
            var world = hostEditor.ManualWorld;
            world.SetSecondOfDay(18_000);
            world.DayOfMonth = 3;
            world.TimeSpeed = 2;
            hostEditor.WorldTimeline.WeatherSequence =
                [new() { WeatherId = 73, Seconds = .45f }, new() { WeatherId = 74, Seconds = .45f }];
            hostEditor.StartDirectTime();
            hostEditor.PlayWeatherSequence();
            Wait(() => guestWorld.Current is { DayOfMonth: 3, ApplyTime: true, ApplyWeather: true, WeatherId: 73 or 74 } &&
                guestWorld.Current.SecondOfDay > 18_005 && Revision("-w", playback: true) > 0 && Revision("-t", playback: true) > 0,
                "a play command sends both sequence and clock anchors to a guest without those authored tracks");

            long weatherRevision = Revision("-w", playback: true);
            long timeRevision = Revision("-t", playback: true);
            int guestStart = guestWorld.Current!.SecondOfDay;
            var seen = new HashSet<byte>();
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 1150)
            {
                // The initiating client publishes nothing during the observation.
                guest.Advance(guestLayout, _ => false);
                if (guestWorld.Current is { ApplyWeather: true } frame) seen.Add(frame.WeatherId);
                Thread.Sleep(8);
            }
            if (!seen.SetEquals([73, 74]) || guestWorld.Current!.SecondOfDay - guestStart < 90 ||
                Revision("-w", playback: true) != weatherRevision || Revision("-t", playback: true) != timeRevision)
                throw new InvalidOperationException("Weather or time needed fresh publisher snapshots to keep playing.");
            Console.WriteLine("PASS weather changes and time progresses locally while the source is idle");

            clock.Restart();
            while (clock.ElapsedMilliseconds < 950) { Tick(); Thread.Sleep(8); }
            if (Revision("-w", playback: true) != weatherRevision || Revision("-t", playback: true) != timeRevision)
                throw new InvalidOperationException("Steady world playback repeatedly rewrote the room playback anchors.");
            Console.WriteLine("PASS steady playback keeps both world record revisions unchanged with the sender online");

            guestEditor.StopDirectTime();
            guestEditor.StopDirectWeather();
            Wait(() => guestWorld.Current is { } stopped &&
                hostWorld.Current is { } partner && stopped.SecondOfDay == partner.SecondOfDay &&
                stopped.WeatherId == partner.WeatherId && Revision("-t", playback: false) > timeRevision &&
                Revision("-w", playback: false) > weatherRevision, "another member stops both lanes at the displayed values");
            int heldSecond = guestWorld.Current!.SecondOfDay;
            byte heldWeather = guestWorld.Current.WeatherId;
            clock.Restart();
            while (clock.ElapsedMilliseconds < 500) { Tick(); Thread.Sleep(8); }
            if (guestWorld.Current?.SecondOfDay != heldSecond || guestWorld.Current.WeatherId != heldWeather)
                throw new InvalidOperationException("A stale playback plan restarted after another member stopped it.");

            hostEditor.StopDirectWorld();
            hostEditor.WorldTimeline.Keyframes =
            [
                new() { Time = 0, WeatherId = 43, DayOfMonth = 5, MinuteOfDay = 100, PlayTime = true, TimeSpeed = 1 },
                new() { Time = .3f, ApplyTime = false, WeatherId = 44 },
            ];
            hostEditor.WorldTimeline.EndHoldSeconds = 1;
            hostEditor.PlayDirector();
            Wait(() => guestWorld.Current is { DayOfMonth: 5, WeatherId: 44, ApplyTime: true } &&
                guestWorld.Current.SecondOfDay > 6010,
                "the room plays weather and time from the director's shared world keys using the local clock");
            long directorRevision = Revision("-t", playback: true);
            hostEditor.StopDirectorPlayback();
            Wait(() => Revision("-t", playback: false) > directorRevision,
                "stopping the director leaves no advancing world plan owned by the director");

            long Revision(string suffix, bool playback)
            {
                var room = (AaaMirrorRoomSession?)typeof(AaaMirrorRuntime).GetField("room",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(guest);
                var view = room!.Receiver.View;
                return view.Project.Where(entry =>
                    entry.Key.EndsWith(suffix, StringComparison.Ordinal) &&
                    entry.Value.TryGetProperty("RoomWorld", out var state) &&
                    state.TryGetProperty("Playback", out _) == playback)
                    .Select(entry => view.ProjectRevisions.GetValueOrDefault(entry.Key)).DefaultIfEmpty().Max();
            }
        }

        void Tick()
        {
            host.Advance(hostLayout, _ => false, duty: hostDuty);
            guest.Advance(guestLayout, _ => false, duty: guestDuty);
            party?.Advance(hostLayout, _ => false, duty: hostDuty == null ? null : new MirrorDutyScene(88, 12, 303));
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

    private static unsafe void VerifyProjectionTargetability()
    {
        var actor = new FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject();
        const FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectTargetableFlags ready =
            FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectTargetableFlags.ReadyToDraw;
        actor.TargetableStatus = ready | FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectTargetableFlags.IsTargetable;
        BrioActorSpawnDriver.HideNativeTarget(&actor);
        if (actor.TargetableStatus != ready ||
            (actor.UpdateFlags & FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectUpdateFlags.TargetableStatus) == 0)
            throw new InvalidOperationException("The projection did not clear game targetability while preserving other flags.");
        Console.WriteLine("PASS SDK projection clears native targetability without changing draw readiness");
    }

    private static void CheckLateJoin(Uri? loopback, string invite, Action tick, string hostName,
        string enemyName, Vector3 hostRoot, Action<uint?> setHostLayer, Action triggerPulse,
        TimelineRecorder.Recording.TimelineController hostEditor, TestGame hostGame, WorldProbe hostWorld,
        Action<bool> hideSpectators)
    {
        var game = new TestGame { ModelsReady = true, NetworkFixture = true };
        using var editor = game.CreateEditor(world: new WorldProbe());
        game.AttachScene(editor);
        var localPlayer = Native(game, 71, "Independent viewer", "Player");
        var localRow = editor.AddActorWorkspaceEntry(localPlayer);
        var viewer = new AaaMirrorRuntime(editor, TestGame.CreateLog(), () => "Late viewer",
            localPlayer: () => localPlayer, fixtureRelay: loopback);
        AaaHostDutyEffects? received = null;
        RoomDutyFilterRequest? requested = null;
        var worldVfx = new RoomDutyVfxPlayback(game.SceneDriver);
        var schedulerVfx = new RoomDutyVfxPlayback(game.SceneDriver, scheduler: true);
        var scope = new MirrorDutyLayout(88, 23);
        game.MissingVfxAssets.Add(DutyWorldVfx[2].Asset);
        viewer.ApplyRoomDutyVfx = (layout, effect) =>
        {
            nint address = layout == null ? 0 : 1;
            long now = Environment.TickCount64;
            bool matched = scope.Layers.Selection is uint layer && effect?.Effects.LayerSelection?.Key == layer;
            worldVfx.Update(matched ? address : 0, effect, [DutyWorldVfx[0]], now);
            schedulerVfx.Update(address, effect, [DutySchedulerVfx[0] with { Instance = 201, AgeMs = 76 }], now);
        };
        viewer.ApplyRoomDutyEffects = (_, effect) => received = effect;
        viewer.RequestRoomDutyFilter = stage => requested = stage;
        const string isolated = "layout-v2:9C10000500000058:1:0:0";
        string viewingLayout = "layout-v2:9C10000700000059:1:0:0";
        RoomAreaOffer? followedArea = null;
        try
        {
            hideSpectators(true);
            viewer.Join(invite);
            Wait(() => viewer.Snapshot.HasRoom, "independent late viewer joins without changing its layout");
            viewer.SetPreview(true, MirrorRootDisplay.Default);
            Wait(() => HasBrioReplica(editor, localPlayer.Name), "own preview retains its original layout");
            Wait(() => viewer.Snapshot.DutyOffer is { Territory: 88, Content: 12 },
                "guest sees the host's duty offer while remaining in a different scene");
            var offer = viewer.Snapshot.DutyOffer!.Value;
            if (!offer.MatchesResource(0x9C100005, 12) || offer.MatchesResource(0x9C100007, 12) ||
                offer.MatchesResource(0x9C100005, 23) || RoomDutyOffer.Read(offer.Room, offer.HostRole,
                    "layout-v2:9C10000500000058:1:0:13", 12) != null ||
                !offer.SameDuty(offer with { Layout = "layout-v2:9C10000500000058:1:243498:12" }) ||
                offer.SameDuty(offer with { Room = Guid.NewGuid() }))
                throw new InvalidOperationException("Spectator offer was not scoped to the room and local duty resource.");
            Console.WriteLine("PASS spectator offer rejects conflicting native layouts, rooms and content while accepting another phase");
            if (received != null || HasBrioReplica(editor, hostName))
                throw new InvalidOperationException("An unrelated duty was presented.");
            followedArea = viewer.Snapshot.AreaOffer;
            if (followedArea is not { } accepted || !accepted.MatchesDuty(offer))
                throw new InvalidOperationException("The room area's ordinary profile did not match its duty stream.");
            viewingLayout = isolated;
            scope = new MirrorDutyLayout(88, 12) { Layers = new(true, 210046) };
            Wait(() => received?.Effects is { States: [4, 0], Phase: { Weather: 78, TerritoryBgm: 530 } } &&
                editor.ActorWorkspaceEntries.Where(actor => actor.DisplayName == hostName).ToArray() is [var host] &&
                game.Roots.GetValueOrDefault(host.Binding.GameObjectId) == hostRoot &&
                HasBrioReplica(editor, enemyName), "independent CFC-zero viewer receives host motion, enemy and current mechanism state");
            if (!viewer.Snapshot.DutyViewReady)
                throw new InvalidOperationException("A matching spectator layout never became ready.");
            editor.ManualWorld.ApplyTime = true;
            editor.ManualWorld.DayOfMonth = 18;
            editor.ManualWorld.SetSecondOfDay(40013);
            editor.PreviewWorldTime();
            Wait(() => hostWorld.Current is { ApplyTime: true, DayOfMonth: 18, SecondOfDay: 40013 },
                "after following the host into a duty area, the ordinary member can publish a time edit");
            viewer.WatchNetworkDiagnostics();
            Wait(() =>
            {
                viewer.WatchNetworkDiagnostics();
                if (received?.PresentationAt is not { } sceneAt ||
                    viewer.NetworkDiagnostics is not { } diagnostics ||
                    viewer.Snapshot.Roster.Roles.SingleOrDefault(role => role.Name == enemyName) is not { } enemy)
                    return false;
                var hostCursor = diagnostics.Actors.SingleOrDefault(actor => actor.Role == offer.HostRole)?.Applied?.SourceCursorMs;
                var enemyCursor = diagnostics.Actors.SingleOrDefault(actor => actor.Role == enemy.Id)?.Applied?.SourceCursorMs;
                return hostCursor == sceneAt && enemyCursor == sceneAt && received.SampleAt <= sceneAt;
            }, "host actor, separately delivered enemy and scene mechanisms use the exact same source cursor");

            var sourceEnemy = editor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == enemyName);
            editor.SelectActorWorkspaceEntry(sourceEnemy.Id);
            if (editor.SelectedActorWorkspaceEntry?.Id != sourceEnemy.Id)
                throw new InvalidOperationException("The viewer could not select the local representation.");
            game.SourcePosition += new Vector3(12, 0, 4);
            for (int i = 0; i < 80; i++)
            {
                tick();
                AdvanceViewer();
                Thread.Sleep(8);
            }
            if (Projection() != null)
                throw new InvalidOperationException("The host's hide setting allowed a spectator model.");
            Console.WriteLine("PASS the spectator can select the local actor while the host hides the projection");

            hideSpectators(false);
            var aerial = new Vector3(-11, 9, -13);
            game.SourcePosition = aerial;
            game.SourceMotion = new(42, .1f, true, 1);
            Wait(() => Projection() is { } copy && hostEditor.IsPresentationOnlyActor(copy) &&
                       hostGame.Roots.GetValueOrDefault(copy.Binding.GameObjectId) == aerial &&
                       hostGame.AppliedActions.GetValueOrDefault(copy.Binding.GameObjectId) == 42,
                "a matching spectator can show the host its flight and animation on an AAA-only projection");
            var projected = Projection()!;
            hostEditor.SelectActorWorkspaceEntry(projected.Id);
            if (!projected.LocalMirrorSelectionOnly || hostEditor.SelectedActorWorkspaceEntry != projected)
                throw new InvalidOperationException("The host cannot select the projected performer in AAA.");
            Console.WriteLine("PASS the host can select the projection in AAA and the actor uses local-only selection");
            editor.SelectActorWorkspaceEntry(localRow.Id);
            editor.ManualActorAnimationFrame.ActionTimelineId = 44;
            if (!editor.ApplyManualActorAnimation())
                throw new InvalidOperationException("The viewer could not play a manual AAA animation.");
            Wait(() => hostGame.ActionCues.Any(cue => cue.Actor == projected.Binding.GameObjectId && cue.Action == 44) &&
                       received?.Effects.States is [4, 0],
                "a manual viewer action animates only the projection and leaves A's mechanism state intact");
            Wait(HasProjectedVfx,
                "buffered snapshots independently present one missing layout placement and one missing scheduler effect");
            triggerPulse();
            Wait(() => game.SceneFrames.Values.Any(frame => frame.Value.Position == ShortVfx.Position),
                "a short scheduler effect sent only as a completed observation reaches the established viewer");
            var pulse = game.SceneFrames.Single(item => item.Value.Value.Position == ShortVfx.Position);
            game.VfxStages[pulse.Key] = SceneVfxStage.Running;
            Wait(HasProjectedVfx, "the observed VFX interval ends after renderer readiness without removing other effects");
            setHostLayer(null);
            Wait(() => received == null && !HasBrioReplica(editor, hostName) && game.SceneFrames.Count == 1 &&
                game.SceneFrames.Values.Any(frame => frame.Value.Position == DutySchedulerVfx[1].Position) &&
                requested is { Filter: 0 },
                "ambiguous structural transition withholds actors and placements while world-space scheduler effects continue");
            setHostLayer(243498);
            Wait(() => Projection() == null, "the host retires B's projection while B is still in the previous phase");
            Wait(() => requested is { Filter: 243498 } && received == null && !HasBrioReplica(editor, hostName),
                "a confirmed source layer requests local load before admitting playback");
            scope = scope with { Layers = new(true, 243498) };
            Wait(() => received?.Effects.LayerSelection?.Key == 243498 &&
                HasBrioReplica(editor, hostName) && HasBrioReplica(editor, enemyName) &&
                HasProjectedVfx(),
                "a change in active scenery reacquires the match while both raw filter values stay zero");
            Wait(() => Projection() is { } restored && hostEditor.IsPresentationOnlyActor(restored) &&
                       hostGame.Roots.GetValueOrDefault(restored.Binding.GameObjectId) == aerial,
                "the projection resumes when B's local scene reaches A's phase");
            hideSpectators(true);
            Wait(() => Projection() == null, "hiding the spectator projection removes it and leaves the host replay running");
            viewingLayout = "layout-v2:9C10000500000000:1:243498:0";
            scope = scope with { ExplicitLocalFilter = true };
            Wait(() => received?.Effects.LayerSelection?.Key == 243498 && HasBrioReplica(editor, enemyName),
                "a proven explicit local layout accepts the same host stage despite a different raw selector");
            scope = scope with { Layers = new(true, 210046) };
            Wait(() => received == null && !HasBrioReplica(editor, enemyName),
                "different confirmed layers cannot share actors or mechanisms even on the same raw layout");
            scope = scope with { Layers = new(true, 243498) };
            Wait(() => HasBrioReplica(editor, enemyName), "matching evidence restores the spectator's actors");
            viewingLayout = "layout-v2:9C10000600000058:1:96:0";
            Wait(() => received == null && !HasBrioReplica(editor, hostName) && !HasBrioReplica(editor, enemyName) &&
                game.SceneFrames.Count == 0,
                "a different local resource retires transient actors and mechanisms");
            viewingLayout = isolated;
            Wait(() => received?.Effects.States is [4, 0] && HasBrioReplica(editor, hostName) &&
                HasBrioReplica(editor, enemyName), "returning to the matching independent layout reacquires the source");
            followedArea = followedArea.Value with { Room = Guid.NewGuid() };
            Wait(() => !viewer.Snapshot.DutyViewReady && received == null &&
                !HasBrioReplica(editor, hostName) && !HasBrioReplica(editor, enemyName) && game.SceneFrames.Count == 0,
                "a stale spectator room token cannot keep actors, mechanics or effects alive");
        }
        finally
        {
            hideSpectators(false);
            viewer.ShutdownOnFramework();
            viewer.ShutdownCompletion.Wait(TimeSpan.FromSeconds(6));
            if (game.SceneFrames.Count != 0) throw new InvalidOperationException("Room exit leaked its layout VFX.");
        }

        TimelineActorEntity? Projection() => hostEditor.ActorWorkspaceEntries
            .SingleOrDefault(actor => actor.DisplayName == localPlayer.Name && hostEditor.IsPresentationOnlyActor(actor));

        void AdvanceViewer() => viewer.Advance(viewingLayout, _ => false, dutyViewingLayout: scope, followedArea: followedArea);

        bool HasProjectedVfx() => game.SceneFrames.Count == 2 &&
            game.SceneFrames.Values.Any(frame => frame.Value.Position == DutyWorldVfx[1].Position) &&
            game.SceneFrames.Values.Any(frame => frame.Value.Position == DutySchedulerVfx[1].Position);

        void Wait(Func<bool> condition, string message)
        {
            var timeout = Stopwatch.StartNew();
            while (!condition())
            {
                if (timeout.Elapsed.TotalSeconds > 16) throw new TimeoutException(message);
                tick();
                AdvanceViewer();
                Thread.Sleep(8);
            }
            Console.WriteLine("PASS " + message);
        }
    }

    private static readonly AaaDutyVfx[] DutyWorldVfx =
    [
        new(101, 1, "vfx/a.avfx", new(1, 2, 3), Quaternion.Identity, Vector3.One, 1f, Vector4.One),
        new(102, 2, "vfx/a.avfx", new(4, 5, 6), Quaternion.Identity, Vector3.One, .75f, new(.3f, .4f, .5f, 1)),
        new(103, 3, "vfx/uninstalled.avfx", new(7, 8, 9), Quaternion.Identity, Vector3.One, 1f, Vector4.One)
    ];
    private static readonly AaaDutyVfx[] DutySchedulerVfx =
    [
        new AaaDutyVfx(105, 5, "vfx/b.avfx", new(20, 2, 3), Quaternion.Identity, Vector3.One, 1, Vector4.One)
            { AgeMs = 60 },
        new AaaDutyVfx(106, 6, "vfx/b.avfx", new(20, 2, 3), Quaternion.Identity, Vector3.One, 1, Vector4.One)
            { AgeMs = 75 }
    ];
    private static readonly AaaDutyVfx ShortVfx = new(300, 7, "vfx/short.avfx",
        new Vector3(60, 2, 3), Quaternion.Identity, Vector3.One, 1, Vector4.One);

    private static AaaDutyVfxPulse[] RecentPulse(long started)
    {
        const int duration = 35;
        long age = Environment.TickCount64 - started;
        return age >= duration && age <= duration + AaaDutyVfxPulse.RetainMs
            ? [new(ShortVfx with { AgeMs = (int)age }, duration)] : [];
    }

    private static unsafe void VerifyDutyWorldVfx()
    {
        var sample = DutyWorldVfx[0];
        var file = new FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.ApricotResourceHandle();
        file.LoadState = 7;
        "vfx/a.avfx"u8.CopyTo(new Span<byte>(file.FileName.Buffer, 16));
        file.FileName.Length = 10;
        file.FileName.Capacity = 15;
        var resource = new FFXIVClientStructs.FFXIV.Client.Graphics.Vfx.VfxResourceObject { ApricotResourceHandle = &file };
        var job = new Brio.Game.VFX.Intertop.VfxResourceInstance { JobHandle = 222, Speed = 1 };
        var scheduler = (FFXIVClientStructs.FFXIV.Client.Graphics.Vfx.VfxResourceInstance*)&job;
        scheduler->VfxResourceObject = &resource;
        var draw = new FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject
        {
            Color = Vector4.One, VfxResourceInstance = scheduler
        };
        draw.DrawObject.IsVisible = true;
        draw.DrawObject.Object.Position = sample.Position;
        draw.DrawObject.Object.Scale = Vector3.One;
        draw.DrawObject.Object.Rotation = Quaternion.Identity;
        var entry = new FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer.VfxLayoutInstance { GraphicsObject = &draw };
        var instance = (FFXIVClientStructs.FFXIV.Client.LayoutEngine.ILayoutInstance*)&entry;
        instance->IsActive = true;
        instance->Id.Type = FFXIVClientStructs.FFXIV.Client.LayoutEngine.InstanceType.Vfx;
        if (NativeDutyWorldVfx.ReadInstance(instance, sample.Instance, out ulong identity) != sample || identity != 222)
            throw new InvalidOperationException("The layout VFX descriptor lost its installed AVFX, pose or scheduler job.");
        job.JobHandle = 0;
        if (NativeDutyWorldVfx.ReadInstance(instance, sample.Instance, out _) != null)
            throw new InvalidOperationException("An ended scheduler job was observed as visible.");
        Console.WriteLine("PASS SDK reads the active layout VFX descriptor and excludes a stopped scheduler");
        VerifySchedulerGraph(&draw, &job);

        var options = new JsonSerializerOptions { IncludeFields = true };
        var snapshot = new AaaDutyEffects(Guid.NewGuid(), 12, 0, [], []) { WorldVfx = DutyWorldVfx };
        AaaDutyEffects? Decode(AaaDutyEffects state) => AaaDutyEffects.Read(
            JsonSerializer.SerializeToElement(new { DutyEffects = state }, options), 12);
        if (Decode(snapshot)?.WorldVfx is not { } decoded || !decoded.SequenceEqual(DutyWorldVfx) ||
            Decode(snapshot with { WorldVfx = [] })?.WorldVfx is not [] ||
            Decode(snapshot with { WorldVfx = [sample, sample] }) != null ||
            Decode(snapshot with { WorldVfx = [sample with { Asset = "vfx/../a.avfx" }] }) != null ||
            Decode(snapshot with { WorldVfx = [sample with { Speed = -1 }] }) != null)
            throw new InvalidOperationException("Layout VFX snapshot accepted invalid data or lost the explicit stop signal.");
        Console.WriteLine("PASS SDK layout VFX payload preserves transforms and rejects aliasing and invalid resources");
        if (Decode(snapshot with { SchedulerVfx = DutySchedulerVfx })?.SchedulerVfx is not { } schedulerSamples ||
            !schedulerSamples.SequenceEqual(DutySchedulerVfx) ||
            Decode(snapshot with { WorldVfx = null, SchedulerVfx = [sample] }) != null ||
            Decode(snapshot with { WorldVfx = null, SchedulerVfx = [sample with { AgeMs = -1 }] }) != null)
            throw new InvalidOperationException("The scheduler channel did not enforce its scoped timing fields.");
        Console.WriteLine("PASS SDK scheduler payload requires a valid onset age and remains independent of the layout channel");

        var game = new TestGame();
        var playback = new RoomDutyVfxPlayback(game.SceneDriver);
        const string layout = "layout-v2:9C10000500000058:1:0:12";
        playback.Update(1, new(layout, snapshot with { WorldVfx = [sample] }), [], 0);
        string id = game.SceneFrames.Keys.Single();
        var moved = sample with { Position = sample.Position + Vector3.UnitX, Speed = 2 };
        playback.Update(1, new(layout, snapshot with { WorldVfx = [moved] }), [], 50);
        if (game.SceneFrames.GetValueOrDefault(id) is not { Speed: 2 } frame || frame.Value.Position != moved.Position)
            throw new InvalidOperationException("The room did not update the existing effect instance.");
        playback.Update(1, new(layout, snapshot with { WorldVfx = [moved with { Generation = 2 }] }), [], 100);
        if (game.SceneFrames.Count != 1 || game.SceneFrames.ContainsKey(id))
            throw new InvalidOperationException("A different scheduler generation reused the previous instance.");
        playback.Update(1, new(layout, snapshot with { WorldVfx = [] }), [], 150);
        if (game.SceneFrames.Count != 0) throw new InvalidOperationException("A stopped effect persisted in the viewer.");
        Console.WriteLine("PASS SDK moves an existing room VFX, replaces a new job and unloads a finished snapshot");

        var standalone = new RoomDutyVfxPlayback(game.SceneDriver, scheduler: true);
        var schedulerFrame = snapshot with { SchedulerVfx = DutySchedulerVfx };
        standalone.Update(1, new(layout, schedulerFrame), [DutySchedulerVfx[0] with { Instance = 201, AgeMs = 75 }], 200);
        if (game.SceneFrames.Count != 1) throw new InvalidOperationException("One local graph effect suppressed two remote jobs.");
        standalone.Update(1, new(layout, schedulerFrame), [DutySchedulerVfx[0] with { Instance = 201, AgeMs = 3000 }], 250);
        if (game.SceneFrames.Count != 2) throw new InvalidOperationException("An unrelated older job suppressed a new instance.");
        standalone.Update(1, new(layout, schedulerFrame with { SchedulerVfx = [] }), [], 300);
        if (game.SceneFrames.Count != 0) throw new InvalidOperationException("Ended standalone jobs persisted after their snapshot.");
        Console.WriteLine("PASS SDK scheduler deduplication is one-to-one and requires compatible onset and placement");
        VerifyShortVfxPlayback();
    }

    private static void VerifyShortVfxPlayback()
    {
        var game = new TestGame();
        var playback = new RoomDutyVfxPlayback(game.SceneDriver, scheduler: true);
        var snapshot = new AaaDutyEffects(Guid.NewGuid(), 12, 0, [], []) { SchedulerVfx = [] };
        var shortEffect = new AaaDutyVfxPulse(ShortVfx with { AgeMs = 55 }, 35);
        var saved = snapshot with { PulsesMeasuredAt = 90, SchedulerPulses = [shortEffect] };
        if (saved.AtPublishTime(115).SchedulerPulses is not [{ Effect.AgeMs: 80 }] ||
            saved.AtPublishTime(840).SchedulerPulses is not [])
            throw new InvalidOperationException("A reused frame reset the pulse onset or retained an expired effect.");
        const string layout = "layout-v2:9C10000500000058:1:0:12";
        AaaHostDutyEffects State(long at, AaaDutyVfxPulse[]? pulse = null, AaaDutyVfx[]? active = null) =>
            new(layout, snapshot with { SchedulerVfx = active ?? [], SchedulerPulses = pulse }) { SampleAt = at };

        playback.Update(1, State(1000, [shortEffect]), [], 50);
        if (game.SceneFrames.Count != 0) throw new InvalidOperationException("A late viewer replayed an ended effect.");
        playback.Update(1, State(1120, [shortEffect]), [], 170);
        string id = game.SceneFrames.Keys.Single();
        game.VfxStages[id] = SceneVfxStage.WaitingResource;
        playback.Update(1, State(1120, [shortEffect]), [], 260);
        if (!game.SceneFrames.ContainsKey(id)) throw new InvalidOperationException("Pulse duration elapsed before resource readiness.");
        game.VfxStages[id] = SceneVfxStage.Running;
        playback.Update(1, State(1120, [shortEffect]), [], 300);
        playback.Update(1, State(1150, [shortEffect with { Effect = shortEffect.Effect with { AgeMs = 85 } }]), [], 336);
        if (game.SceneFrames.Count != 0) throw new InvalidOperationException("A repeated ended pulse was restarted.");
        Console.WriteLine("PASS SDK short effects wait for renderer readiness, play once, and stop at the observed duration");

        var onceActive = ShortVfx with { Instance = 301, Generation = 8, AgeMs = 10 };
        playback.Update(1, State(1200, active: [onceActive]), [], 400);
        if (game.SceneFrames.Count != 1) throw new InvalidOperationException("The active scheduler snapshot was not played.");
        playback.Update(1, State(1240), [], 430);
        playback.Update(1, State(1250, [new(onceActive with { AgeMs = 60 }, 45)]), [], 440);
        if (game.SceneFrames.Count != 0) throw new InvalidOperationException("An already observed active effect was replayed as a pulse.");
        playback.Clear();
        playback.Update(1, State(1280, [new(onceActive with { AgeMs = 90 }, 45)]), [], 480);
        if (game.SceneFrames.Count != 0) throw new InvalidOperationException("Reconnect replayed a historical completed effect.");
        var matchingLocal = new AaaDutyVfxPulse(ShortVfx with { Instance = 7, AgeMs = 56 }, 35);
        playback.Update(1, State(1380, [shortEffect]), [], 580, [matchingLocal]);
        if (game.SceneFrames.Count != 0) throw new InvalidOperationException("A completed local match played twice.");
        Console.WriteLine("PASS SDK completed effects respect join and reconnect baselines, native matches and prior active playback");
    }

    private static unsafe void VerifySchedulerGraph(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject* draw,
        Brio.Game.VFX.Intertop.VfxResourceInstance* job)
    {
        var vtable = new SceneObject.ObjectVirtualTable { GetObjectType = &SchedulerObjectType };
        SceneObject root = default;
        var node = (SceneObject*)draw;
        root.ChildObject = node;
        node->ParentObject = &root;
        node->NextSiblingObject = node;
        node->VirtualTable = &vtable;
        var scanner = new NativeDutySchedulerVfx();
        var none = new HashSet<nint>();
        var excluded = new HashSet<nint> { (nint)node };
        job->JobHandle = 222;
        var initial = scanner.ReadChildren(&root, none, none, 16, 100);
        var stable = scanner.ReadChildren(&root, none, none, 16, 250);
        job->JobHandle = 223;
        var replaced = scanner.ReadChildren(&root, none, none, 16, 300);
        if (initial is not [{ AgeMs: 0 } first] || stable is not [{ AgeMs: 150 } active] ||
            replaced is not [{ AgeMs: 0 } restart] || first.Instance != active.Instance || first.Instance == restart.Instance ||
            scanner.ReadChildren(&root, excluded, none, 16, 350) is not [] ||
            scanner.ReadChildren(&root, none, excluded, 16, 400) is not [])
            throw new InvalidOperationException("Scene graph observation mixed layout or AAA-owned VFX, or lost native job identity.");
        root.ChildObject = null;
        if (scanner.ReadChildren(&root, none, none, 16, 500) is not [])
            throw new InvalidOperationException("A detached render object remained in the scene snapshot.");
        Console.WriteLine("PASS SDK observes world-root VFX jobs, excludes layout and AAA ownership, and retires absent objects");
        root.ChildObject = node;
        job->JobHandle = 224;
        var flash = scanner.ReadChildren(&root, none, none, 16, 600)!.Single();
        root.ChildObject = null;
        scanner.ReadChildren(&root, none, none, 16, 620);
        if (scanner.ReadPulses(650).Single(pulse => pulse.Effect.Instance == flash.Instance) is
                not { DurationMs: 20, Effect.AgeMs: 50 } ||
            scanner.ReadPulses(1371).Length != 0)
            throw new InvalidOperationException("An observed effect shorter than one publication frame was lost or never expired.");
        Console.WriteLine("PASS SDK retains a 20 ms observation between publication frames with bounded source history");
    }

    [UnmanagedCallersOnly]
    private static unsafe SceneObjectType SchedulerObjectType(SceneObject* _) => SceneObjectType.VfxObject;

    private static void VerifyDutyFilterFollow()
    {
        const uint original = 210046, next = 243498;
        var scope = new MirrorDutyLayout(88, 12);
        var explicitScope = scope with { ExplicitLocalFilter = true };
        const string rawLocal = "layout-v2:9C10000500000000:1:243498:0";
        const string host = "layout-v2:9C10000500000058:1:0:12";
        if (scope.MatchesResource(rawLocal, host) || !explicitScope.MatchesResource(rawLocal, host) ||
            explicitScope.Matches(rawLocal, host))
            throw new InvalidOperationException("Explicit selector was accepted without the local-ownership scope.");

        var visit = Guid.NewGuid();
        var follow = new RoomDutyFilterFollow();
        follow.Set(new(scope, visit, next), 100);
        if (follow.Choose(scope, 0, original, 499, null, Compatible) != null ||
            follow.Choose(new(89, 12), 0, original, 500, null, Compatible) != null ||
            follow.Choose(scope, 0, original, 500, null, (_, _) => false) != null ||
            follow.Choose(scope, 0, original, 500, null, Compatible) is not { Raw: next, Layer: next, Restoring: false } forward ||
            forward.Matches(next, original) || forward.Matches(0, next) || !forward.Matches(next, next))
            throw new InvalidOperationException("Dispatch and readback did not require the correct local selector and scenery.");
        follow.Set(new(scope, visit, 0), 510);
        if (follow.Choose(scope, next, next, 990, (0, original), Compatible) != null)
            throw new InvalidOperationException("Unknown transitional evidence dispatched a reload or early restore.");
        follow.Set(null, 1_000);
        if (follow.Choose(scope, next, next, 1_000, (0, original), Compatible) is not
                { Raw: 0, Layer: original, Restoring: true } restore ||
            restore.Matches(0, next) || !restore.Matches(0, original))
            throw new InvalidOperationException("Leaving did not load the saved raw selector and confirm the saved scenery.");
        Console.WriteLine("PASS duty filter decisions retain the original raw selector and require matching scenery readback");

        static bool Compatible(uint from, uint to) => from != to && (from is original or next) && (to is original or next);
    }

    private static void VerifyStructuralEvidence()
    {
        var checksum = new Aaa.MapStageRebuild.ColdStageLayoutProof.LayerKey(1, 50);
        var first = new Aaa.MapStageRebuild.ColdStageLayoutProof.LayerKey(1, 51);
        var second = new Aaa.MapStageRebuild.ColdStageLayoutProof.LayerKey(1, 52);
        var catalog = new Aaa.MapStageRebuild.ColdStageLayoutProof.Catalog("bg/test.lvb",
        [
            new(10, 88, 12, [new(checksum, "", [new(1, 201)]), new(first, "", [new(1, 202)])]),
            new(11, 88, 12, [new(checksum, "", [new(1, 201)]), new(second, "", [new(1, 203)])]),
            new(12, 89, 12, [new(checksum, "", [new(1, 201)])]),
        ]);
        var compatible = DutyLayerEvidence.Candidates([new(10, 88, 12), new(11, 88, 0), new(12, 89, 12),
            new(13, 88, 19), new(14, 88, 12), new(14, 88, 12)], 88, 12);
        var proof = new DutyLayerEvidence(catalog, compatible);
        if (!compatible.SequenceEqual(new uint[] { 10, 11 }) || !proof.Differing.SetEquals([first, second]) ||
            proof.Identify(new HashSet<Aaa.MapStageRebuild.ColdStageLayoutProof.LayerKey> { first }).Selection != 10 ||
            proof.Identify(new HashSet<Aaa.MapStageRebuild.ColdStageLayoutProof.LayerKey> { second }).Selection != 11 ||
            proof.Identify(new HashSet<Aaa.MapStageRebuild.ColdStageLayoutProof.LayerKey> { first, second }).Selection.HasValue ||
            proof.Identify(new HashSet<Aaa.MapStageRebuild.ColdStageLayoutProof.LayerKey>()).Selection.HasValue)
            throw new InvalidOperationException("Structural layer proof did not require positive and unique evidence.");
        var selectionOnly = new AaaDutyEffects(Guid.NewGuid(), 12, 0, [], []) { LayerSelection = new(11) };
        var wire = System.Text.Json.JsonSerializer.SerializeToElement(new { DutyEffects = selectionOnly });
        if (AaaDutyEffects.Read(wire, 12)?.LayerSelection?.Key != 11)
            throw new InvalidOperationException("Structural evidence could not be sent without a mechanism table.");
        Console.WriteLine("PASS structural selector requires unique scoped LVB rows and positive distinguishing scenery");
    }

    private static unsafe void VerifyDutyPhaseProjection()
    {
        var layout = new FFXIVClientStructs.FFXIV.Client.LayoutEngine.LayoutManager { InitState = 7, FestivalStatus = 5 };
        var environment = new FFXIVClientStructs.FFXIV.Client.Graphics.Environment.EnvManager { ActiveWeather = 77 };
        var first = NativeDutyEffects.ReadPhase(&layout, &environment, 529)
            ?? throw new InvalidOperationException("The SDK phase reader did not return the settled layout values.");
        if (first.Weather != 77 || first.TerritoryBgm != 529 || first.Festivals.Length != 0)
            throw new InvalidOperationException("The SDK phase reader did not return the configured native values.");
        layout.FestivalStatus = 1;
        if (NativeDutyEffects.ReadPhase(&layout, &environment, 529) != null)
            throw new InvalidOperationException("The SDK reader sampled a festival transition.");

        var second = new AaaDutyPhase(78, 530, []);
        var catalog = new[] { first, second };
        if (HyDutyAtmosphere.Resolve(catalog, new(99, 530, []), []) != null ||
            HyDutyAtmosphere.Resolve(catalog, second, [new(51, 1)]) != null ||
            HyDutyAtmosphere.Resolve(catalog, new(78, 999, []), []) is not { Weather: 78, TerritoryBgm: null })
            throw new InvalidOperationException("Unknown weather, festival layout or soundtrack was applied.");
        var overlay = new HyDutyAtmosphere();
        HyDutyAtmosphere.Weather original = new(2, 1.7f), weather = original;
        ushort music = 200;
        overlay.Update(first, weather, music, true, value => weather = value, value => music = value);
        if (weather.Id != 77 || music != 529) throw new InvalidOperationException("The phase did not set both channels.");
        weather = new(4, .8f);
        overlay.Update(second, weather, music, false, value => weather = value, value => music = value);
        if (weather != new HyDutyAtmosphere.Weather(4, .8f) || music != 530)
            throw new InvalidOperationException("The phase changed the user's override or blocked music.");
        overlay.Update(second, weather, music, true, value => weather = value, value => music = value);
        overlay.Update(null, weather, music, true, value => weather = value, value => music = value);
        if (weather != new HyDutyAtmosphere.Weather(4, .8f) || music != 200)
            throw new InvalidOperationException("Room exit did not restore the most recent local weather and the original music.");
        Console.WriteLine("PASS SDK phase reads only stable native values and projects reversible catalog weather and music");
    }

    private static unsafe void VerifyDutyEffectProjection()
    {
        var table = new FFXIVClientStructs.FFXIV.Client.Game.InstanceContent.ContentDirector.MapEffectList
        {
            ContentDirectorManagedSGRowId = 520,
            ItemCount = 3
        };
        table.Items[0].LayoutId = 150;
        table.Items[0].State = 1;
        table.Items[1].LayoutId = 250;
        table.Items[1].State = 3;
        var source = NativeDutyEffects.Read(&table, 12, Guid.NewGuid())
            ?? throw new InvalidOperationException("Mechanism list was not captured from the SDK fixture.");
        if (source.LayoutIds is not [150, 250, 0] || source.States is not [1, 3, 0])
            throw new InvalidOperationException("Map-effect identity or order was lost during the SDK read.");
        MapEffectBounds();
        const string localLayout = "layout-v2:9C10000500000058:1:92:0";
        const string remoteLayout = "layout-v2:9C10000500000058:1:92:12";
        var layoutScope = new MirrorDutyLayout(88, 12);
        if (!layoutScope.Matches(localLayout, remoteLayout) || !layoutScope.Matches(remoteLayout, localLayout) ||
            new MirrorDutyLayout(88, 23).Matches(localLayout, remoteLayout) ||
            new MirrorDutyLayout(89, 12).Matches(localLayout, remoteLayout) ||
            layoutScope.Matches(localLayout, "layout-v2:9C10000500000058:1:93:12") ||
            layoutScope.Matches(localLayout, "layout-v2:9C10000600000058:1:92:12"))
            throw new InvalidOperationException("Mechanism replay accepted the wrong duty or layout filter.");
        var apply = new HyDutyEffectReplay(source);
        var timelines = new Dictionary<(int, ushort), ushort> { [(0, 1)] = 11, [(0, 2)] = 21, [(0, 4)] = 41, [(1, 4)] = 42 };
        var writes = new List<(int, ushort, ushort)>();
        var current = source;
        bool Write(int slot, ushort state, ushort timeline)
        {
            writes.Add((slot, state, timeline));
            current = current with { States = current.States.ToArray() };
            current.States[slot] = state;
            return true;
        }
        var changed = source with { States = [4, 4, 9] };
        apply.Advance(current, changed with { Group = 521 }, timelines, Write);
        apply.Advance(current, changed with { LayoutIds = [250, 150, 0] }, timelines, Write);
        if (writes.Count != 0) throw new InvalidOperationException("A different effect list was modified.");
        apply.Advance(current, changed, timelines, Write);
        apply.Advance(current, changed, timelines, Write);
        apply.Advance(current, changed with { States = [2, 4, 9] }, timelines, Write);
        if (!apply.Restore(current, Write)) throw new InvalidOperationException("Reversible state failed to restore.");
        if (!writes.SequenceEqual(new (int, ushort, ushort)[] { (0, 4, 41), (0, 2, 21), (0, 1, 11) }))
            throw new InvalidOperationException("Reversible mechanism updates changed an unrecognized slot or lost the baseline.");
        apply.Advance(current, changed, timelines, Write);
        current.States[0] = 9;
        int next = writes.Count;
        apply.Restore(current, Write);
        if (writes.Count != next) throw new InvalidOperationException("Restore overwrote an external mechanism change.");
        current = source;
        apply.Advance(current, changed, timelines, Write);
        if (apply.Restore(current, (_, _, _) => false))
            throw new InvalidOperationException("Failed native readback was reported as a successful restore.");
        Console.WriteLine("PASS SDK effect table and projection enforce group, slot identity and reversible catalog states");

        static void MapEffectBounds()
        {
            var other = new FFXIVClientStructs.FFXIV.Client.Game.InstanceContent.ContentDirector.MapEffectList
            {
                ContentDirectorManagedSGRowId = 520,
                ItemCount = 129
            };
            if (NativeDutyEffects.Read(&other, 12, Guid.NewGuid()) != null)
                throw new InvalidOperationException("Out-of-bounds map effect list was accepted.");
        }
    }

    private static bool HasBrioReplica(TimelineRecorder.Recording.TimelineController editor, string name) =>
        editor.ActorWorkspaceEntries.Any(actor => actor.DisplayName == name && editor.OwnsMirrorVirtualActor(actor));

    private static ActorBinding Native(TestGame game, ushort id, string name, string kind,
        uint? entityId = null, uint? baseId = null)
    {
        game.NativeSources.Add(id);
        game.Roots[id] = new(id % 50, 2, 3);
        game.Rotations[id] = .1f;
        return new() { ObjectIndex = id, GameObjectId = id, EntityId = entityId ?? id,
            DataId = baseId ?? id, Name = name, ObjectKind = kind };
    }

    private static ActorGazePose Parameters(Vector3 torso, Vector3 head, Vector3 eyes) => new()
    {
        Channels = 7, TorsoEnabled = true, TorsoNativeMode = 3, TorsoTarget = torso,
        HeadEnabled = true, HeadNativeMode = 3, HeadTarget = head,
        EyesEnabled = true, EyesNativeMode = 3, EyesTarget = eyes
    };
    private static bool Matches(TestGame game, ulong id, ActorGazePose expected) =>
        game.Gazes.TryGetValue(id, out var actual) &&
        actual is { TorsoEnabled: true, TorsoNativeMode: 3, TorsoNativeTargetId: 0,
            HeadEnabled: true, HeadNativeMode: 3, HeadNativeTargetId: 0,
            EyesEnabled: true, EyesNativeMode: 3, EyesNativeTargetId: 0 } &&
        actual.TorsoTarget == expected.TorsoTarget && actual.HeadTarget == expected.HeadTarget &&
        actual.EyesTarget == expected.EyesTarget;

    private static ActorGazePose LookingAt(ulong id) => new()
    {
        Channels = 7, TorsoEnabled = true, HeadEnabled = true, EyesEnabled = true,
        TorsoNativeMode = 1, HeadNativeMode = 1, EyesNativeMode = 1,
        TorsoNativeTargetId = id, HeadNativeTargetId = id, EyesNativeTargetId = id
    };
}
