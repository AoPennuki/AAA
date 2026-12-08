using System.Numerics;
using System.Diagnostics;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;
using Brio.Files;
using Brio.Game.Actor.Appearance;

internal static class NetworkRuntimeProbe
{
    internal static void Run(bool interruptLink = true, bool expectRootEditAcks = false, bool checkOutputOwner = false)
    {
        VerifyPoseWire(new Uri(Environment.GetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST")!)).GetAwaiter().GetResult();
        var hostGame = new TestGame { ModelsReady = true, SourceX = 8 };
        var guestGame = new TestGame { ModelsReady = true, SourceX = 16, SourceHasDataPath = true };
        var extraPeerGame = new TestGame { ModelsReady = true, SourceX = 32 };
        using var hostEditor = hostGame.CreateEditor(useLiveVfx: true);
        using var guestEditor = guestGame.CreateEditor(useLiveVfx: true);
        using var extraEditor = extraPeerGame.CreateEditor();
        hostGame.AttachScene(hostEditor);
        guestGame.AttachScene(guestEditor);
        extraPeerGame.AttachScene(extraEditor);
        ActorBinding Player(string name) => new() { GameObjectId = 71, ObjectIndex = 1, Name = name };
        var host = TestGame.CreateNetworkRuntime(hostEditor, TestGame.CreateLog(), hasAnimation: id => id == 42, localPlayer: () => Player("A"));
        var extra = TestGame.CreateNetworkRuntime(extraEditor, TestGame.CreateLog(), () => "QA third", id => id == 42, () => Player("C"));
        using var proxy = interruptLink ? new NetworkDropProxy(new Uri(Environment.GetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST")!)) : null;
        if (proxy != null) Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", proxy.Endpoint.AbsoluteUri);
        var guest = TestGame.CreateNetworkRuntime(guestEditor, TestGame.CreateLog(), () => "QA B", id => id == 42, () => Player("B"));
        hostGame.NetworkFixture = guestGame.NetworkFixture = true;
        guestGame.SourceAnimationReady = false;
        var lightA = hostEditor.AddSceneObject(SceneObjectKind.PointLight, "", displayName: "Glass A")!;
        var lightB = guestEditor.AddSceneObject(SceneObjectKind.SpotLight, "", displayName: "Glass B")!;
        var hostExisting = Spawn(hostGame, hostEditor, "A before room", 81, 1)[0];
        Spawn(guestGame, guestEditor, "B before room", 91, 1);
        string? deliveryFailure = null;
        try
        {
            host.Create();
            Until(() => host.Snapshot.Invitation != null, "create with automatic player");
            var shortCode = host.Snapshot.Invitation!;
            if (shortCode.Length != 14 || !NetworkRoomCode.TryNormalize(shortCode, out var compact))
                throw new InvalidOperationException("Expected grouped 12-character room code");
            hostGame.MirrorSpawnReady = false;
            guest.Join(compact.ToLowerInvariant());
            Until(() => Read("A", guestEditor)?.Root.Position.X == 8 &&
                host.Snapshot.Receive is { CanSpawn: false, Showing: 0, Subscribed: > 0, WaitReason.Length: > 0 } &&
                Read("B", hostEditor) == null,
                "one-way visibility is diagnosed as a local spawn failure even on the same client build");
            hostGame.MirrorSpawnReady = true;
            Until(() => Read("B", hostEditor)?.Root.Position.X == 16 && Read("A", guestEditor)?.Root.Position.X == 8,
                "both auto-publish native players and receive mirror state without selecting actors");
            Console.WriteLine("PASS host displays guest when optional data path cannot be applied and native guest animation state cannot be read");
            guestGame.SourceAnimationReady = true;
            Until(() => host.Snapshot.Roster.Roles.Length == 4 && Read("B before room 1", hostEditor) != null && Read("A before room 1", guestEditor) != null &&
                Find(guestEditor, "Glass A") != null && Find(hostEditor, "Glass B") != null,
                "existing local units and objects share automatically on create and join");
            hostGame.SourceX = 10;
            guestGame.SourceX = 18;
            hostGame.SourceYaw = .4f;
            guestGame.SourceYaw = .8f;
            Until(() => Read("B", hostEditor)?.Root is { Rotation: .8f, Position.X: 18 } &&
                Read("A", guestEditor)?.Root is { Rotation: .4f, Position.X: 10 } &&
                hostGame.Roots.Values.Any(root => root.X == 18) && guestGame.Roots.Values.Any(root => root.X == 10),
                "simultaneous moves update inspector model and output drivers");
            MeasureContinuousPlay();
            hostGame.SourceX = 10;
            guestGame.SourceX = 18;
            Until(() => Read("A", guestEditor)?.Root.Position.X == 10, "final motion state converges");
            host.SetPreview(true, MirrorRootDisplay.Default);
            Until(() => hostEditor.ActorWorkspaceEntries.Count == 4 &&
                hostEditor.ActorWorkspaceEntries.Count(actor => actor.DisplayName == "A") == 1 &&
                hostEditor.ActorWorkspaceEntries.Count(actor => actor.DisplayName == "A before room 1") == 1,
                "own preview makes only the local player ghost");

            var newLight = hostEditor.AddSceneObject(SceneObjectKind.PointLight, "", displayName: "Created in room")!;
            guestEditor.AddSceneObject(SceneObjectKind.SpotLight, "", displayName: "Guest created in room");
            SceneObjectEntry? Find(TimelineRecorder.Recording.TimelineController e, string name) =>
                e.SceneObjects.SingleOrDefault(x => x.Name == name);
            Until(() => Find(guestEditor, "Created in room") != null && Find(hostEditor, "Guest created in room") != null &&
                hostEditor.SceneObjects.Count == 4 && guestEditor.SceneObjects.Count == 4,
                "new objects share without clicking and remote mirrors are not republished");
            var mirrorA = Find(guestEditor, "Glass A")!;
            var mirrorB = Find(hostEditor, "Glass B")!;
            Move(hostEditor, lightA, 13);
            Move(guestEditor, lightB, 27);
            var intensity = guestEditor.SceneObjectEditorFrame(mirrorA).Clone();
            intensity.LightIntensity = 5;
            guestEditor.UpdateSceneObjectFrame(mirrorA, intensity, beginEdit: true);
            Until(() => guestEditor.SceneObjectEditorFrame(mirrorA).Value.Position.X == 13 &&
                hostEditor.SceneObjectEditorFrame(lightA).LightIntensity == 5 &&
                guestGame.SceneFrames.GetValueOrDefault(mirrorA.Id)?.LightIntensity == 5 &&
                hostGame.SceneFrames.GetValueOrDefault(lightA.Id)?.Value.Position.X == 13 &&
                hostEditor.SceneObjectEditorFrame(mirrorB).Value.Position.X == 27,
                "cross-publisher position and intensity on same object merge in panel and output");
            if (lightA.Initial.Value.Position.X == 13 || lightA.Initial.LightIntensity == 5 || mirrorA.Keys.Count != 0)
                throw new InvalidOperationException("Live state entered authored data");
            var advancedLight = new SceneLightSettings(SceneLightFalloff.Cubic, 1.25f, DynamicShadows: true, ShadowFar: 36);
            var lightDraft = hostEditor.SceneObjectEditorFrame(lightA).Clone();
            lightDraft.LightSettings = advancedLight;
            hostEditor.UpdateSceneObjectFrame(lightA, lightDraft, beginEdit: true);
            Until(() => hostEditor.SceneObjectEditorFrame(lightA).LightSettings == advancedLight &&
                guestEditor.SceneObjectEditorFrame(mirrorA) is { LightIntensity: 5, Value.Position.X: 13 } shown &&
                shown.LightSettings == advancedLight, "advanced light settings publish through object metadata and preserve live edits");
            if (lightA.Initial.LightSettings != advancedLight || lightA.Initial.Value.Position.X == 13 || lightA.Initial.LightIntensity == 5)
                throw new InvalidOperationException("Saving authored light settings copied unrelated room properties into the project.");

            extra.Join(host.Snapshot.Invitation!);
            Until(() => extra.Snapshot.Roster.Roles.Length == 5 &&
                Find(extraEditor, "Glass A") is { } joined &&
                extraEditor.SceneObjectEditorFrame(joined).LightIntensity == 5 &&
                extraEditor.SceneObjectEditorFrame(joined).Value.Position.X == 13,
                "late join renders the current merged scene");
            if (proxy != null)
            {
                var stableMember = guest.Snapshot.MemberId;
                var stableMirror = hostEditor.ActorWorkspaceEntries.Single(a => a.DisplayName == "B");
                var stableRoot = hostGame.Roots[stableMirror.Binding.GameObjectId];
                proxy.Disconnect();
                Until(() => host.Snapshot.Roster.Members.Any(m => m.Id == stableMember && !m.Online) &&
                    hostEditor.ActorWorkspaceEntries.Contains(stableMirror) &&
                    hostEditor.SceneObjects.Contains(mirrorB) &&
                    hostGame.Roots.GetValueOrDefault(stableMirror.Binding.GameObjectId) == stableRoot,
                    "temporary network loss keeps the displayed actor and furniture while reconnecting");
                guestGame.SourceX = 22;
                Until(() => host.Snapshot.Roster.Members.Any(m => m.Id == stableMember && m.Online) &&
                    Read("B", hostEditor)?.Root.Position.X == 22 &&
                    hostEditor.ActorWorkspaceEntries.Single(a => a.DisplayName == "B") == stableMirror,
                    "reconnect resumes member, role and mirror identity");
            }
            var hostUnits = Spawn(hostGame, hostEditor, "A virtual", 82);
            Spawn(guestGame, guestEditor, "B virtual", 92);
            Until(() => host.Snapshot.Roster.Roles.Length == 9 &&
                Read("B virtual 1", hostEditor) != null && Read("B virtual 2", hostEditor) != null &&
                Read("A virtual 1", guestEditor) != null && Read("A virtual 2", guestEditor) != null,
                "new virtual units share concurrently without choosing them");
            var editableA = guestEditor.ActorWorkspaceEntries.Single(a => a.DisplayName == "A virtual 2");
            Until(() => guest.ReadRootEditState(editableA) != null, "editable virtual actor has server property versions");
            if (expectRootEditAcks) hostGame.RejectRootWritesFor = 84UL;
            guest.EditRoot(editableA, "position", new Vector3(71, 2, 3));
            if (expectRootEditAcks)
            {
                Until(() => guest.ReadRootEditState(editableA)?.Position.X == 71 && hostGame.Roots[84UL].X == 84,
                    "confirmed position is observable while native root application is failing");
                hostGame.Roots[84UL] = new(86, 2, 3);
                hostGame.Rotations[84UL] = .65f;
                Until(() => guest.ReadRootEditState(editableA) is { Position.X: 71, Yaw: .65f } &&
                    hostGame.Roots[84UL].X == 86, "new yaw arrives while unsynchronized position samples stay fenced");
                hostGame.RejectRootWritesFor = null;
            }
            hostGame.Rotations[84] = .65f;
            Until(() => hostGame.Roots.GetValueOrDefault(84UL).X == 71 &&
                Read("A virtual 2", guestEditor)?.Root is { Position.X: 71, Rotation: .65f },
                "guest position and owner yaw on the same actor converge through server versions and native driver");
            if (expectRootEditAcks)
            {
                hostGame.Roots[84UL] = new(72, 2, 3);
                Until(() => guest.ReadRootEditState(editableA) is { Position.X: 72, Yaw: .65f },
                    "successful controller-thread application unblocks subsequent native position captures");
            }
            if (hostUnits[1].RootTimeline.Keyframes.Count != 0)
                throw new InvalidOperationException("Live actor edit entered authored data");
            var loopActor = hostUnits[1];
            var actorId = loopActor.Binding.GameObjectId;
            var remoteActor = editableA.Binding.GameObjectId;
            int cueCount = guestGame.ActionCues.Count(cue => cue.Actor == remoteActor && cue.Action == 42);
            hostGame.WetnessSource = actorId;
            hostEditor.ToggleActorLoop(loopActor.Id);
            if (!hostEditor.IsActorLoopPlaying(loopActor.Id)) throw new Exception("Actor loop did not start");
            hostEditor.ToggleActorLoop(loopActor.Id);
            if (hostEditor.IsActorLoopPlaying(loopActor.Id) || !hostGame.PausedAnimations.Contains(actorId))
                throw new Exception("The actor row loop did not pause");
            hostEditor.ToggleActorLoop(loopActor.Id);
            if (!hostEditor.IsActorLoopPlaying(loopActor.Id) || hostGame.PausedAnimations.Contains(actorId))
                throw new Exception("The actor row loop did not resume");
            const string vfx = "vfx/common/eff/aaa_fixture.avfx";
            if (!hostGame.LiveVfx!.TryPlayManual(loopActor.Binding, new ActorVfxEventKeyframe { ResourcePath = vfx }))
                throw new Exception("Fixture actor VFX did not start");
            Until(() => guestGame.ActionCues.Count(cue => cue.Actor == remoteActor && cue.Action == 42) > cueCount &&
                guestGame.VfxPreviews.Contains((vfx, remoteActor)) &&
                Read(loopActor.DisplayName, guestEditor)?.Parameters.Any(parameter => parameter.Channel == ActorParameterChannel.Wetness) == true,
                "individual loop pauses and resumes; unsupported wetness output does not block live action and VFX");
            if (hostEditor.ActorWorkspaceEntries.Count(actor => actor.DisplayName == loopActor.DisplayName) != 1)
                throw new Exception("A newly shared own virtual actor created another local phantom");

            var kept = Find(guestEditor, "Created in room")!;
            Move(hostEditor, newLight, 43);
            Until(() => guestEditor.SceneObjectEditorFrame(kept).Value.Position.X == 43,
                "placement arrives before pausing sharing");
            var keptActor = guestEditor.ActorWorkspaceEntries.Single(a => a.DisplayName == "A virtual 1");
            var keptActorNativeId = keptActor.Binding.GameObjectId;
            hostUnits[0].RootTimeline.Keyframes.Add(new() { Id = "authored-room-root", Time = 2, Position = new(18, 3, 7) });
            hostUnits[0].AnimationTimeline.Keyframes.Add(new() { Id = "authored-room-action", Time = 3, ActionTimelineId = 42 });
            Until(() => guest.HasReceivedActorTrack(keptActor, "root") && guest.HasReceivedActorTrack(keptActor, "animation"),
                "root and animation keyframes arrive on the authored actor track channel");
            if (checkOutputOwner)
            {
                var local = guestEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == "B virtual 1");
                const string group = "Mixed playback fixture";
                guestEditor.SelectActorWorkspaceEntry(local.Id);
                var localPosition = new Vector3(106, 2, 3);
                guestEditor.ActorTimeline.Keyframes.Add(new() { Time = 0, Position = localPosition });
                guestEditor.ActorTimeline.Keyframes.Add(new() { Time = 2, Position = localPosition });
                guestEditor.SelectActorWorkspaceEntry(keptActor.Id);
                var livePosition = guestGame.Roots[keptActorNativeId];
                var liveActionCount = guestGame.StartedAnimations.GetValueOrDefault(keptActorNativeId);
                var effectId = guestGame.VfxPreviewIds[(vfx, remoteActor)];
                guestGame.AnimationResets.Clear();

                guestEditor.SetDirectorCurrentTime(0, evaluate: false);
                guestEditor.PlayDirector();
                guestEditor.Update(.1f);
                if (!guestEditor.IsDirectorPlaying || guestGame.Roots[local.Binding.GameObjectId] != localPosition ||
                    guestGame.Roots[keptActorNativeId] != livePosition)
                    throw new Exception($"Local director wrote a reserved mirror root: expected {livePosition}, got {guestGame.Roots[keptActorNativeId]}");
                guestEditor.PausePlayback();
                guestEditor.StopDirectorPlayback();
                if (guestGame.AnimationResets.Contains(keptActorNativeId) || guestGame.PausedAnimations.Contains(keptActorNativeId) ||
                    guestGame.StartedAnimations.GetValueOrDefault(keptActorNativeId) != liveActionCount ||
                    !guestGame.SceneFrames.ContainsKey(effectId))
                    throw new Exception("Local director transport changed the reserved actor playback or removed a mirrored effect.");
                Console.WriteLine("PASS local director advances local root and keeps remote root, animation and mirrored VFX through pause and stop");

                guestEditor.SelectActorWorkspaceEntry(keptActor.Id);
                guestEditor.PlayActor();
                guestEditor.PlayActorAnimation();
                if (guestEditor.IsActorPlaying || guestEditor.IsActorAnimationPlaying ||
                    guestEditor.PlayActorFromStartLoop(keptActor.Id))
                    throw new Exception("An individual local transport started on the reserved actor.");
                local.GroupName = keptActor.GroupName = group;
                if (guestEditor.PlayActorGroup(group) != 1 || guestGame.Roots[keptActorNativeId] != livePosition ||
                    !guestEditor.IsActorLoopPlaying(local.Id) || guestEditor.IsActorLoopPlaying(keptActor.Id))
                    throw new Exception("Mixed group failed to preserve the reserved actor and play the local actor.");
                guestEditor.StopActorGroup(group);
                Console.WriteLine("PASS individual and mixed group transports leave reserved mirror actors to the receiver");
            }
            host.SetActorSharing(false, hostUnits[0].Id, hostExisting.Id);
            host.SetObjectSharing(newLight.Id, false);
            Until(() => Read("A virtual 1", guestEditor) == null && Read("A before room 1", guestEditor) == null &&
                Read("A virtual 2", guestEditor) != null && guestEditor.IsRetainedRoomSceneObject(kept) &&
                Find(guestEditor, "Glass A") != null && hostEditor.ActorWorkspaceEntries.Contains(hostUnits[0]) &&
                hostEditor.SceneObjects.Contains(newLight) && host.Snapshot.Roster.Roles.Length == 7 &&
                guestEditor.IsRetainedRoomActor(keptActor) && guestGame.Roots.ContainsKey(keptActorNativeId) &&
                keptActor.RootTimeline.Keyframes.Any(key => key.Id == "authored-room-root" && key.Position.Y == 3) &&
                keptActor.AnimationTimeline.Keyframes.Any(key => key.Id == "authored-room-action" && key.Time == 3),
                "pausing sharing keeps the placed object, actor model, and authored tracks locally");
            long keepPausedUntil = Environment.TickCount64 + 2200;
            Until(() => Environment.TickCount64 >= keepPausedUntil, "advance through multiple automatic discovery scans");
            bool firstActorReturned = Read("A virtual 1", guestEditor) != null;
            bool secondActorReturned = Read("A before room 1", guestEditor) != null;
            float keptPosition = guestEditor.SceneObjectEditorFrame(kept).Value.Position.X;
            bool keptInArchive = guestEditor.SceneObjectsArchive().Any(entry => entry.Id == kept.Id);
            int rosterCount = host.Snapshot.Roster.Roles.Length;
            if (firstActorReturned || secondActorReturned || keptPosition != 43 || !keptInArchive || rosterCount != 7)
                throw new InvalidOperationException($"Shared state changed after pausing: actors returned {firstActorReturned}/{secondActorReturned}, "
                    + $"retained X {keptPosition}, archived {keptInArchive}, roster {rosterCount}.");
            host.SetActorSharing(true, hostUnits[0].Id, hostExisting.Id);
            host.SetObjectSharing(newLight.Id, true);
            Until(() => Read("A virtual 1", guestEditor) != null && Read("A before room 1", guestEditor) != null &&
                ReferenceEquals(Find(guestEditor, "Created in room"), kept) && guestEditor.IsRoomSceneReplica(kept) &&
                host.Snapshot.Roster.Roles.Length == 9 && guestEditor.IsTransientRoomActor(keptActor) &&
                guestEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == keptActor.DisplayName) == keptActor,
                "resuming sharing reuses the kept object and actor model without another copy");
            var keptGuestAvatar = hostEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == "B");
            var keptHostAvatar = guestEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == "A");
            var lastHostRoot = guestGame.Roots[keptHostAvatar.Binding.GameObjectId];
            var lastGuestRoot = hostGame.Roots[keptGuestAvatar.Binding.GameObjectId];
            guest.Leave();
            Until(() => (hostEditor.IsLiveSceneMirror(mirrorB) || hostEditor.IsRetainedRoomSceneObject(mirrorB)) && Read("B", hostEditor) == null &&
                hostEditor.SceneObjects.Contains(lightA) && guestEditor.SceneObjects.Contains(lightB) &&
                guestEditor.IsRetainedRoomSceneObject(mirrorA) &&
                hostEditor.IsRetainedRoomActor(keptGuestAvatar) && guestEditor.IsRetainedRoomActor(keptHostAvatar) &&
                hostGame.Roots.GetValueOrDefault(keptGuestAvatar.Binding.GameObjectId) == lastGuestRoot &&
                guestGame.Roots.GetValueOrDefault(keptHostAvatar.Binding.GameObjectId) == lastHostRoot &&
                keptHostAvatar.RootTimeline.Keyframes.SingleOrDefault()?.Position == lastHostRoot &&
                keptGuestAvatar.RootTimeline.Keyframes.SingleOrDefault()?.Position == lastGuestRoot,
                "leaving keeps the last actor models and placed objects on both ends");
            host.Leave();
            extra.Leave();
            Until(() => !host.Snapshot.HasRoom && !host.Snapshot.Busy && !guest.Snapshot.Busy && !extra.Snapshot.Busy,
                "both players fully close the previous room");
            guest.Create();
            Until(() => guest.Snapshot is { Hosting: true, Invitation: not null }, "the former guest opens the next room");
            host.Join(guest.Snapshot.Invitation!);
            Until(() => Read("B", hostEditor)?.Root.Position.X != null && Read("A", guestEditor)?.Root.Position.X != null,
                "the same receivers still display both players after swapping host and guest");
            var activeHostAvatar = hostEditor.ActorWorkspaceEntries.Single(actor =>
                actor.DisplayName == "B" && hostEditor.ReadRoomActorFrame(actor) != null);
            guest.Leave();
            Until(() => !host.Snapshot.HasRoom && hostEditor.IsRetainedRoomActor(activeHostAvatar) &&
                hostGame.Roots.ContainsKey(activeHostAvatar.Binding.GameObjectId),
                "room closure retains actors after receiver completion");
            if (deliveryFailure != null) throw new InvalidOperationException(deliveryFailure);
        }
        finally { extra.ShutdownOnFramework(); guest.ShutdownOnFramework(); host.ShutdownOnFramework(); }

        void MeasureContinuousPlay()
        {
            const int durationMs = 4200;
            const float speed = 3;
            long started = Stopwatch.GetTimestamp(), startClock = Environment.TickCount64;
            ulong mirroredHost = guestEditor.ActorWorkspaceEntries.Single(a => a.DisplayName == "A").Binding.GameObjectId;
            int startedAnimations = guestGame.StartedAnimations.GetValueOrDefault(mirroredHost);
            var hostId = host.Snapshot.PlayerRole!.Value;
            var guestId = guest.Snapshot.PlayerRole!.Value;
            var sentStart = host.ReadPlayerLiveCounts();
            var guestSentStart = guest.ReadPlayerLiveCounts();
            var timings = new List<double>();
            var arrivals = new List<long>();
            var reverseArrivals = new List<long>();
            var displayLag = new List<double>();
            int renderCount = 0, progressing = 0;
            float? previous = null, previousReverse = null;
            float maxStep = 0;
            long lastSequence = 0, reverseSequence = 0;

            for (int i = 0; ; i++)
            {
                var target = Math.Min(durationMs, i * 1000d / 60);
                var wait = target - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (wait > 0) Thread.Sleep(TimeSpan.FromMilliseconds(wait));
                var now = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (now >= durationMs) break;
                hostGame.SourceX = 10 + (float)(now / 1000) * speed;
                guestGame.SourceX = 18 - (float)(now / 1000) * speed;
                long frameStart = Stopwatch.GetTimestamp();
                host.Advance("qa.lvb", _ => false);
                guest.Advance("qa.lvb", _ => false);
                timings.Add(Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds);
                Observe(guest.ReadReceivedActor(hostId), ref lastSequence, arrivals);
                Observe(host.ReadReceivedActor(guestId), ref reverseSequence, reverseArrivals);

                // Ignore the first second of ramp-up and measure both directions while inputs are continuous.
                if (now < 1000 || Read("A", guestEditor)?.Root.Position.X is not { } x ||
                    Read("B", hostEditor)?.Root.Position.X is not { } remoteX) continue;
                renderCount++;
                if (previous is { } p && previousReverse is { } reverse)
                {
                    float step = x - p;
                    maxStep = Math.Max(maxStep, Math.Max(Math.Abs(step), Math.Abs(remoteX - reverse)));
                    if (step > .0001f && reverse - remoteX > .0001f) progressing++;
                }
                previous = x; previousReverse = remoteX;
                displayLag.Add(now - (x - 10) / speed * 1000);
            }
            double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
            var sent = host.ReadPlayerLiveCounts();
            var guestSent = guest.ReadPlayerLiveCounts();
            var gaps = arrivals.Zip(arrivals.Skip(1), (a, b) => (double)(b - a)).ToArray();
            if (gaps.Length == 0 || displayLag.Count == 0) throw new Exception("Insufficient motion samples");
            double mean = gaps.Average();
            double jitter = Math.Sqrt(gaps.Average(gap => Math.Pow(gap - mean, 2)));
            Console.WriteLine($"MOTION host send={(sent.Sent-sentStart.Sent)/elapsed:F1} Hz acknowledged={(sent.Accepted-sentStart.Accepted)/elapsed:F1} Hz " +
                $"guest send={(guestSent.Sent-guestSentStart.Sent)/elapsed:F1} Hz receive={arrivals.Count/elapsed:F1}/{reverseArrivals.Count/elapsed:F1} Hz");
            Console.WriteLine($"MOTION render={timings.Count/elapsed:F1} Hz paired progress={progressing}/{renderCount} max step={maxStep:F3} " +
                $"median view delay={Percentile(displayLag,.5):F0}ms arrival jitter={jitter:F1}ms framework both p95={Percentile(timings,.95):F2}ms");
            if (arrivals.Count / elapsed < 14 || reverseArrivals.Count / elapsed < 14)
            {
                deliveryFailure = $"Motion stream delivery below 14 Hz: {arrivals.Count / elapsed:F1}/{reverseArrivals.Count / elapsed:F1} Hz.";
                Console.WriteLine("FAIL " + deliveryFailure);
            }
            if (progressing < renderCount * .85 || maxStep > .32)
                throw new InvalidOperationException("Motion was discontinuous over the measured render interval");
            if (guestGame.StartedAnimations.GetValueOrDefault(mirroredHost) != startedAnimations)
                throw new InvalidOperationException("The buffered renderer restarted an unchanged animation ID");
            Console.WriteLine("PASS continuous two-way rendering across frames without restarting the current animation");

            void Observe(MirrorState? sample, ref long sequence, List<long> time)
            {
                if (sample == null || sample.Sequence == sequence) return;
                sequence = sample.Sequence;
                time.Add(Environment.TickCount64 - startClock);
            }

            static double Percentile(List<double> samples, double p)
            {
                samples.Sort();
                return samples[(int)((samples.Count - 1) * p)];
            }
        }

        static TimelineRecorder.Entities.TimelineActorEntity[] Spawn(TestGame game,
            TimelineRecorder.Recording.TimelineController editor, string prefix, ushort start, int count = 2)
        {
            return Enumerable.Range(1, count).Select(i =>
            {
                ushort id = (ushort)(start + i);
                game.OwnForNetworkTest(id);
                game.Roots[id] = new(id, 2, 3);
                game.Rotations[id] = .4f;
                return editor.AddActorWorkspaceEntry(new()
                    { ObjectIndex = id, GameObjectId = id, Name = $"{prefix} {i}" });
            }).ToArray();
        }

        static void Move(TimelineRecorder.Recording.TimelineController e, SceneObjectEntry entry, float x)
        {
            var draft = e.SceneObjectEditorFrame(entry).Clone();
            var v = draft.Value;
            v.Position = v.Position with { X = x };
            draft.Value = v;
            e.UpdateSceneObjectFrame(entry, draft, beginEdit: true);
        }

        static AaaMappedFrame? Read(string name, TimelineRecorder.Recording.TimelineController e) =>
            e.ActorWorkspaceEntries.Where(actor => actor.DisplayName == name)
                .Select(e.ReadRoomActorFrame).FirstOrDefault(frame => frame != null);

        void Until(Func<bool> predicate, string label)
        {
            long start = Environment.TickCount64;
            var end = start + 30000;
            while (!predicate())
            {
                host.Advance("qa.lvb", _ => false);
                guest.Advance("qa.lvb", _ => false);
                extra.Advance("qa.lvb", _ => false);
                if (Environment.TickCount64 > end) throw new Exception(label + " timed out " +
                    host.Snapshot.Status + "/" + guest.Snapshot.Status + " roles " + host.Snapshot.Roster.Roles.Length);
                Thread.Sleep(10);
            }
            Console.WriteLine($"PASS {label} ({Environment.TickCount64 - start} ms)");
        }
    }

    private static async Task VerifyPoseWire(Uri relay)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(relay.IsLoopback ? 8 : 45));
        var ct = timeout.Token;
        using var publisher = await MirrorPublisher.ConnectRoomAsync(relay, ct);
        var host = publisher.RoomAccess!.Member;
        var invite = await host.OpenNetworkRoomAsync(ct);
        var member = new MirrorRoomMember(relay, invite.RoomCode, "Pose QA");
        if (!await member.EnterNetworkRoomAsync(invite, ct)) throw new Exception("pose receiver admission");
        var role = Guid.NewGuid();
        var bone = new ActorBoneId("j_f_ago", 0, ActorBoneSlot.Character);
        var profile = AaaMirrorPayloads.Profile(role, "qa-layout", "qa-rig", [bone],
            new() { Character = new AnamnesisCharaFile { Race = Races.Hyur, ModelType = 17 } });
        var change = new ActorBoneAdjustment(new(.125f, 0, 0), Quaternion.Identity, null);
        var face = new ActorFaceOverride(ActorFaceControl.JawOpen, .5f);
        var effects = new AaaLiveEffects(true, [], null, new() { LeftOpening = 23, RightOpening = 67 }, []) { FaceControls = [face] };
        var frame = AaaMirrorPayloads.Frame(profile, new() { Position = new(2, 3, 4), Rotation = .4f },
            [new() { ActionTimelineId = 42, Speed = 1 }], effects, true, true, () =>
                new(new Dictionary<ActorBoneId, ActorBoneAdjustment> { [bone] = change }, new Dictionary<ActorBoneId, Vector3>()));
        var ack = await publisher.PublishActorProfileAsync(profile, ct);
        if (!(await publisher.PublishActorStateAsync(profile, frame, ack.Revision, ct)).Accepted) throw new Exception("pose publish");
        await member.ReadRosterAsync(ct);
        await using var sub = await MirrorSubscriber.ConnectRoomAsync(member, new(), [role], ct);
        while (await sub.ReadNextAsync(ct) is { } read)
        {
            if (read.View.Actors.GetValueOrDefault(role)?.State is not { } state) continue;
            var mapped = AaaMirrorPayloads.ReadFrame(profile, MirrorActorPackets.ReadFrame(state.Data, profile), "qa-rig", _ => null);
            if (mapped.Root.Position != new Vector3(2,3,4) || mapped.Root.Rotation != .4f ||
                mapped.Animation.Single().ActionTimelineId != 42 || !mapped.PoseMode || mapped.Bones[bone] != change ||
                mapped.Eyes is not { LeftOpening: 23, RightOpening: 67 } || mapped.FaceControls.Single() != face)
                throw new Exception("actor payload mismatch");
            Console.WriteLine("PASS actual AAA payload root, yaw, animation, jaw control, eyelids, FK bone over WebSocket");
            return;
        }
        throw new IOException("Pose subscription ended");
    }
}
