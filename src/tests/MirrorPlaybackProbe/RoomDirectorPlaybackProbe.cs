using System.Diagnostics;
using System.Numerics;
using NAudio.Wave;
using Brio.Game.Actor.Appearance;
using Brio.Game.Types;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class RoomDirectorPlaybackProbe
{
    private const string Layout = "room-director-playback.lvb";
    private const float AudioStart = 17;

    internal static void RunWithActors(Uri endpoint)
    {
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", endpoint.AbsoluteUri);
        var hostGame = new TestGame { ModelsReady = true, NetworkFixture = true };
        var guestGame = new TestGame { ModelsReady = true, NetworkFixture = true };
        var observerGame = new TestGame { ModelsReady = true, NetworkFixture = true };
        using var hostEditor = hostGame.CreateEditor();
        using var guestEditor = guestGame.CreateEditor();
        using var observerEditor = observerGame.CreateEditor();
        Seed(hostEditor, hostGame, 81, completeRole: true);
        Seed(guestEditor, guestGame, 91, completeRole: true);
        var hostActor = hostEditor.ActorWorkspaceEntries.Single();
        var guestActor = guestEditor.ActorWorkspaceEntries.Single();
        observerGame.OwnForNetworkTest(93);
        observerGame.Roots[93] = new(7, 0, 0);
        observerGame.Rotations[93] = 0;
        observerEditor.AddActorWorkspaceEntry(new() { Name = "Authored role", GameObjectId = 93, ObjectIndex = 93 });

        var host = TestGame.CreateNetworkRuntime(hostEditor, TestGame.CreateLog(), () => "Director host");
        var guest = TestGame.CreateNetworkRuntime(guestEditor, TestGame.CreateLog(), () => "Director guest");
        var observer = TestGame.CreateNetworkRuntime(observerEditor, TestGame.CreateLog(), () => "Independent actor");
        Verify();

        void Verify()
        {
            try
            {
                host.Create();
                PumpUntil(() => host.Snapshot.Invitation != null, "host creates the actor deduplication room");
                guest.Join(host.Snapshot.Invitation!);
                observer.Join(host.Snapshot.Invitation!);
                PumpUntil(() => Seen(hostEditor) == 2 && Seen(guestEditor) == 2 && Seen(observerEditor) == 2,
                    "before the director starts, all clients receive both remote actors, even when names match");
                var hostRole = host.Snapshot.Roster.Roles.Single(role => role.Owner == host.Snapshot.MemberId).Id;
                var observerHost = observerEditor.ActorWorkspaceEntries.Single(actor => actor.MirrorAssignment?.RoleId == hostRole);
                PumpUntil(() => observer.ReadRootEditState(observerHost) != null,
                    "the observer normally sees editable live root versions");

                host.FollowRoomDirector(true);
                guest.FollowRoomDirector(true);
                PumpUntil(() => host.DirectorSync.CanSend, "matching authored projects verify before the room starts");
                host.SendRoomDirector(RoomDirectorOperation.Play);
                PumpUntil(() => hostEditor.IsDirectorPlaying && guestEditor.IsDirectorPlaying &&
                    Seen(hostEditor) == 1 && Seen(guestEditor) == 1 && Seen(observerEditor) == 2,
                    "only opted-in matching projects suppress the duplicate slot, preserving the same-name unrelated actor");
                Require(!hostEditor.IsMirrorActorPinned(hostActor) && !guestEditor.IsMirrorActorPinned(guestActor) &&
                    hostEditor.ReadRoomActorFrame(hostActor) == null && guestEditor.ReadRoomActorFrame(guestActor) == null,
                    "neither local authored actor reserves a remote writer");
                PumpUntil(() => hostGame.Roots.GetValueOrDefault(81UL).X > 2.3f &&
                    guestGame.Roots.GetValueOrDefault(91UL).X > 2.3f &&
                    hostGame.AppliedActions.GetValueOrDefault(81UL) == 42 && guestGame.AppliedActions.GetValueOrDefault(91UL) == 42 &&
                    observer.ReadReceivedActor(hostRole)?.Data.GetProperty("root").GetProperty("position").GetProperty("x").GetSingle() > 2.3f,
                    "authored root and animation run on both local bindings and the observer still receives live root updates");
                PumpUntil(() => observer.ReadRootEditState(observerHost) == null &&
                    observer.ReadReceivedActor(hostRole)?.Data.GetProperty("root").TryGetProperty("versions", out _) == false,
                    "the relay delivers the authored transform without another editable root version");

                int hostSpawns = hostGame.Spawns, guestSpawns = guestGame.Spawns;
                PumpUntil(() => host.DirectorSync.CanSend, "room director accepts a pause");
                host.SendRoomDirector(RoomDirectorOperation.Pause);
                PumpUntil(() => hostEditor.IsPlaybackPaused && guestEditor.IsPlaybackPaused && host.DirectorSync.CanSend,
                    "both authored actors pause with the director");
                host.SendRoomDirector(RoomDirectorOperation.Seek, 4);
                PumpUntil(() => Math.Abs(guestEditor.DirectorCurrentTime - 4) < .001f && host.DirectorSync.CanSend,
                    "both authored actors reach the sought cursor");
                Require(Seen(hostEditor) == 1 && Seen(guestEditor) == 1 && hostGame.Spawns == hostSpawns && guestGame.Spawns == guestSpawns,
                    "pause and seek do not create transient duplicates between command revisions");

                guest.FollowRoomDirector(false);
                PumpUntil(() => !guest.DirectorSync.Enabled && Seen(hostEditor) == 2 && Seen(guestEditor) == 2,
                    "opting out restores live mirrors without stopping the host's held cursor");
                guest.FollowRoomDirector(true);
                PumpUntil(() => Seen(hostEditor) == 1 && Seen(guestEditor) == 1 && Math.Abs(guestEditor.DirectorCurrentTime - 4) < .001f,
                    "rejoining from the paused cursor restores the single authored representation");
                host.SendRoomDirector(RoomDirectorOperation.Stop);
                PumpUntil(() => Seen(hostEditor) == 2 && Seen(guestEditor) == 2 &&
                    observer.ReadRootEditState(observerHost) != null,
                    "stop restores normal mirrors and live root editing");
                Require(hostEditor.ActorWorkspaceEntries.Contains(hostActor) && guestEditor.ActorWorkspaceEntries.Contains(guestActor) &&
                    !hostGame.Deletions.Contains(81UL) && !guestGame.Deletions.Contains(91UL),
                    "ownership changes preserve the two authored models");
            }
            finally
            {
                observer.ShutdownOnFramework();
                guest.ShutdownOnFramework();
                host.ShutdownOnFramework();
            }
        }

        static int Seen(TimelineController editor) => editor.ActorWorkspaceEntries.Count(editor.IsTransientRoomActor);

        void PumpUntil(Func<bool> condition, string label)
        {
            var time = Stopwatch.StartNew();
            long last = Stopwatch.GetTimestamp();
            while (time.Elapsed < TimeSpan.FromSeconds(12))
            {
                long now = Stopwatch.GetTimestamp();
                float delta = (float)Stopwatch.GetElapsedTime(last, now).TotalSeconds;
                last = now;
                hostEditor.Update(delta);
                guestEditor.Update(delta);
                observerEditor.Update(delta);
                host.Advance(Layout, _ => false);
                guest.Advance(Layout, _ => false);
                observer.Advance(Layout, _ => false);
                if (condition()) { Console.WriteLine("PASS " + label); return; }
                Thread.Sleep(12);
            }
            throw new InvalidOperationException($"{label}. Host {host.Snapshot} {host.DirectorSync}; guest {guest.Snapshot} {guest.DirectorSync}; observer {observer.Snapshot}");
        }
    }

    internal static void RunWithAudio(Uri endpoint)
    {
        var directory = Directory.CreateTempSubdirectory("aaa-room-audio-");
        try
        {
            string hostPath = Path.Combine(directory.FullName, "host.wav");
            string guestPath = Path.Combine(directory.CreateSubdirectory("guest").FullName, "different-name.wav");
            WriteAudio(hostPath, 250);
            File.Copy(hostPath, guestPath);
            Run(endpoint, (hostPath, guestPath));
        }
        finally { directory.Delete(recursive: true); }
    }

    internal static void Run(Uri endpoint, (string Host, string Guest)? audio = null)
    {
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", endpoint.AbsoluteUri);
        var hostCamera = new Camera();
        var guestCamera = new Camera();
        var hostGame = new TestGame { ModelsReady = true };
        var guestGame = new TestGame { ModelsReady = true };
        using var hostEditor = hostGame.CreateEditor(camera: Wrap(hostCamera));
        using var guestEditor = guestGame.CreateEditor(camera: Wrap(guestCamera));
        Seed(hostEditor, hostGame, 81);
        Seed(guestEditor, guestGame, 91);
        guestEditor.SceneProjectPath = Path.Combine(Path.GetTempPath(), "another-file-name.gaaa");
        guestEditor.SetDirectorCurrentTime(2, evaluate: false);
        Require(Digest(hostEditor) == Digest(guestEditor), "different native bindings, paths and playheads preserve the authored-project fingerprint");
        guestEditor.CameraTimeline.Keyframes[1].Position = new(99, 0, 0);
        Require(Digest(hostEditor) != Digest(guestEditor), "an unsaved timeline change alters the fingerprint");
        guestEditor.CameraTimeline.Keyframes[1].Position = hostEditor.CameraTimeline.Keyframes[1].Position;
        guestEditor.SetDirectorCurrentTime(0, evaluate: false);

        var host = TestGame.CreateNetworkRuntime(hostEditor, TestGame.CreateLog(), () => "Room director host");
        var guest = TestGame.CreateNetworkRuntime(guestEditor, TestGame.CreateLog(), () => "Room director guest");
        string? guestLayout = Layout;
        try
        {
            if (audio is { } media)
            {
                hostEditor.BeginReferenceAudioImport(media.Host);
                guestEditor.BeginReferenceAudioImport(media.Guest);
                PumpUntil(() => !hostEditor.ReferenceAudioLoading && !guestEditor.ReferenceAudioLoading,
                    "both editors decode the reference audio from different local paths");
                Require(hostEditor.ReferenceAudioWaveform is { Duration: 2 } && guestEditor.ReferenceAudioWaveform is { Duration: 2 },
                    "reference WAV decodes to the expected two-second duration on both clients");
                hostEditor.UpdateReferenceAudioSettings(AudioStart, .7f, remember: false);
                guestEditor.UpdateReferenceAudioSettings(AudioStart, .4f, remember: false);
                Require(Digest(hostEditor) == Digest(guestEditor) && guestEditor.ReferenceAudio is { Volume: .4f } reference &&
                    reference.FilePath == media.Guest, "identical audio bytes ignore local paths and monitoring gain");
                guestEditor.UpdateReferenceAudioSettings(AudioStart + .25f, .4f, remember: false);
                Require(Digest(hostEditor) != Digest(guestEditor), "different audio placements change the project fingerprint");
                guestEditor.UpdateReferenceAudioSettings(AudioStart, .4f, remember: false);
            }
            host.Create();
            PumpUntil(() => host.Snapshot.Invitation != null, "runtime opens the room");
            guest.Join(host.Snapshot.Invitation!);
            PumpUntil(() => guest.Snapshot.HasRoom, "the second runtime joins");
            host.FollowRoomDirector(true);
            PumpUntil(() => host.DirectorSync.CanSend, "host verifies its current project before room control");

            host.SendRoomDirector(RoomDirectorOperation.Play);
            PumpUntil(() => hostEditor.IsDirectorPlaying && hostEditor.DirectorCurrentTime > .15f, "scheduled playback runs the actual local director");
            Require(!guestEditor.IsDirectorPlaying && guestCamera.Frame == null,
                "guests keep their local editor until they opt in");
            guest.FollowRoomDirector(true);
            PumpUntil(() => guestEditor.IsDirectorPlaying && guestCamera.Frame != null, "opt-in joins the in-progress playback on the matching local scene");
            PumpUntil(() => Math.Abs(guestEditor.DirectorCurrentTime - hostEditor.DirectorCurrentTime) < .08f &&
                Math.Abs(guestCamera.Frame!.Position.X - hostCamera.Frame!.Position.X) < .08f,
                "two ordinary director updates apply interpolated camera poses at the synchronized cursor");
            PumpUntil(() => hostGame.Roots.GetValueOrDefault(81UL).X > 2 && guestGame.Roots.GetValueOrDefault(91UL).X > 2 &&
                Math.Abs(hostGame.Roots[81].X - guestGame.Roots[91].X) < .08f,
                "both clients independently sample the authored actor root against distinct local bindings");

            host.SendRoomDirector(RoomDirectorOperation.Pause);
            PumpUntil(() => hostEditor.IsPlaybackPaused && guestEditor.IsPlaybackPaused, "room pause freezes both local director transports");
            Require(Math.Abs(hostEditor.DirectorCurrentTime - guestEditor.DirectorCurrentTime) < .001f,
                "both paused editors hold the same confirmed position");

            PumpUntil(() => host.DirectorSync.CanSend, "confirmed pause permits the next command");
            float seek = audio.HasValue ? AudioStart + .35f : 3.5f;
            host.SendRoomDirector(RoomDirectorOperation.Seek, seek);
            PumpUntil(() => Math.Abs(guestEditor.DirectorCurrentTime - seek) < .001f &&
                Math.Abs(hostEditor.DirectorCurrentTime - seek) < .001f,
                "seeking updates both editors to the requested paused frame");
            if (audio.HasValue)
                Require(hostEditor.IsPlaybackPaused && guestEditor.IsPlaybackPaused &&
                    Math.Abs(guestEditor.DirectorCurrentTime - guestEditor.ReferenceAudio!.StartTime - .35f) < .001f,
                    "both clients can seek into the matching reference audio without resuming");
            PumpUntil(() => host.DirectorSync.CanSend, "confirmed seek permits the next command");
            host.SendRoomDirector(RoomDirectorOperation.Stop);
            PumpUntil(() => hostEditor.DirectorCurrentTime == 0 && guestEditor.DirectorCurrentTime == 0 &&
                !hostEditor.IsPlaybackPaused && !guestEditor.IsPlaybackPaused,
                "stop releases both director transports and camera ownership");
            Require(hostCamera.Stops > 0 && guestCamera.Stops > 0, "stop reaches both underlying camera drivers");

            PumpUntil(() => host.DirectorSync.CanSend, "confirmed stop permits play again");
            guestEditor.CameraTimeline.Keyframes[1].Position = new(99, 0, 0);
            PumpUntil(() => !guest.DirectorSync.Enabled && guest.DirectorSync.Status?.Contains("已变更") == true,
                "changing authored data releases following instead of continuing to drive a divergent scene");
            guest.FollowRoomDirector(true);
            host.SendRoomDirector(RoomDirectorOperation.Play);
            PumpUntil(() => hostEditor.IsDirectorPlaying && guest.DirectorSync.Status?.Contains("不一致") == true,
                "a different project stays stopped under the same room command");
            Require(!guestEditor.IsDirectorPlaying, "project mismatch leaves local director ownership untouched");
            guestEditor.CameraTimeline.Keyframes[1].Position = hostEditor.CameraTimeline.Keyframes[1].Position;
            PumpUntil(() => !guest.DirectorSync.Enabled, "changed scene requires explicit verification again");
            guest.FollowRoomDirector(true);
            PumpUntil(() => guestEditor.IsDirectorPlaying, "verified scene can rejoin the active room performance");
            guestLayout = null;
            PumpUntil(() => !guestEditor.IsDirectorPlaying, "map loading releases room camera and playback");
            guestLayout = Layout;
            PumpUntil(() => guestEditor.IsDirectorPlaying, "returning to the pinned layout reacquires current time");
            if (audio is { } liveMedia)
            {
                guestEditor.UpdateReferenceAudioSettings(AudioStart, .2f, remember: false);
                WriteAudio(liveMedia.Guest, 300);
                File.SetLastWriteTimeUtc(liveMedia.Guest, DateTime.UtcNow.AddMinutes(-2));
                PumpUntil(() => !guest.DirectorSync.Enabled && !guestEditor.IsDirectorPlaying &&
                    guest.DirectorSync.Status == TimelineController.RoomDirectorAudioUnavailable,
                    "an out-of-band replacement releases the follower and requests an audio reload");
                guestEditor.BeginReferenceAudioImport(liveMedia.Guest);
                PumpUntil(() => !guestEditor.ReferenceAudioLoading, "guest reloads its replacement WAV");
                Require(guestEditor.ReferenceAudioWaveform?.Duration == hostEditor.ReferenceAudioWaveform?.Duration &&
                    Digest(hostEditor) != Digest(guestEditor), "different PCM bytes with identical duration and size change the fingerprint");
                guest.FollowRoomDirector(true);
                PumpUntil(() => guest.DirectorSync.Status?.Contains("不一致") == true && !guestEditor.IsDirectorPlaying,
                    "different audio content cannot join an active room performance");
                File.Copy(liveMedia.Host, liveMedia.Guest, overwrite: true);
                guestEditor.BeginReferenceAudioImport(liveMedia.Guest);
                PumpUntil(() => !guestEditor.ReferenceAudioLoading && !guest.DirectorSync.Enabled, "replacing the clip requires fresh verification");
                guest.FollowRoomDirector(true);
                PumpUntil(() => guestEditor.IsDirectorPlaying, "restoring the same bytes lets the guest rejoin the active performance");

                PumpUntil(() => host.DirectorSync.CanSend, "the host has a verified control view before loading a new command");
                File.Delete(liveMedia.Host);
                host.SendRoomDirector(RoomDirectorOperation.Pause);
                PumpUntil(() => !host.DirectorSync.Enabled && host.DirectorSync.Status == TimelineController.RoomDirectorAudioUnavailable,
                    "a missing reference file blocks a queued host command before it reaches the relay");
                Require(guestEditor.IsDirectorPlaying, "the relay did not pause the guest for the rejected local command");
            }
            guest.Leave();
            PumpUntil(() => !guest.Snapshot.HasRoom && !guestEditor.IsDirectorPlaying && !guest.DirectorSync.Enabled,
                "leaving relinquishes the room director");
        }
        finally
        {
            guest.ShutdownOnFramework();
            host.ShutdownOnFramework();
        }

        void PumpUntil(Func<bool> condition, string label)
        {
            var time = Stopwatch.StartNew();
            long last = Stopwatch.GetTimestamp();
            while (time.Elapsed < TimeSpan.FromSeconds(9))
            {
                long now = Stopwatch.GetTimestamp();
                float delta = (float)Stopwatch.GetElapsedTime(last, now).TotalSeconds;
                last = now;
                hostEditor.Update(delta);
                guestEditor.Update(delta);
                host.Advance(Layout, _ => false);
                guest.Advance(guestLayout, _ => false);
                if (condition())
                {
                    Console.WriteLine("PASS " + label);
                    return;
                }
                Thread.Sleep(12);
            }
            throw new InvalidOperationException($"{label}. Host {host.Snapshot.Status} {host.DirectorSync}; guest {guest.Snapshot.Status} {guest.DirectorSync}");
        }
    }

    private static SwitchingCameraDriver Wrap(Camera camera) =>
        new(camera, camera, TestGame.CreateLog());

    private static string Digest(TimelineController editor) =>
        TimelineController.FingerprintRoomDirectorProject(editor.CaptureRoomDirectorProject(out var issue)
            ?? throw new InvalidOperationException(issue)) ?? throw new InvalidOperationException("Reference audio verification failed.");

    private static void WriteAudio(string path, short sample)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(8000, 16, 1));
        var bytes = new byte[32_000];
        for (int offset = 0; offset < bytes.Length; offset += 2)
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(offset), sample);
        writer.Write(bytes, 0, bytes.Length);
    }

    private static void Seed(TimelineController editor, TestGame game, ushort nativeId, bool completeRole = false)
    {
        editor.CameraTimeline.Keyframes.Add(new() { Id = "first", Time = 0, Position = Vector3.Zero, LookAt = Vector3.UnitZ, Fov = .78f });
        editor.CameraTimeline.Keyframes.Add(new() { Id = "last", Time = 40, Position = new(40, 0, 0), LookAt = new(40, 0, 1), Fov = .78f });
        game.OwnForNetworkTest(nativeId);
        game.Roots[nativeId] = new(2, 0, 0);
        game.Rotations[nativeId] = 0;
        var actor = editor.AddActorWorkspaceEntry(new() { GameObjectId = nativeId, ObjectIndex = nativeId, Name = "Authored role" });
        actor.RootTimeline.Keyframes.Add(new() { Id = "root-start", Position = new(2, 0, 0) });
        actor.RootTimeline.Keyframes.Add(new() { Id = "root-end", Time = 40, Position = new(42, 0, 0) });
        if (completeRole)
        {
            actor.SavedAppearance = new ActorAppearanceArchive { Character = new() { Race = Races.Hyur, ModelType = 17 } };
            actor.AnimationTimeline.Keyframes.Add(new() { Id = "action", ActionTimelineId = 42, Speed = 1 });
        }
        editor.LoadSelectedWorkspaceEntryToEditors();
    }

    private sealed class Camera : ICameraDriver
    {
        internal CameraKeyframe? Frame { get; private set; }
        internal int Stops { get; private set; }
        public bool IsAvailable => true;
        public string Status => "";
        public bool IsFreeCameraEnabled { get; private set; }
        public bool TryRead(out CameraKeyframe frame) { frame = Frame ?? new(); return true; }
        public bool TryApply(CameraKeyframe frame) { Frame = frame; return true; }
        public bool TryPreview(CameraKeyframe frame) => TryApply(frame);
        public void SetFreeCameraEnabled(bool enabled) => IsFreeCameraEnabled = enabled;
        public void UpdateFreeCamera(float deltaSeconds) { }
        public void StopPlayback() => Stops++;
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
