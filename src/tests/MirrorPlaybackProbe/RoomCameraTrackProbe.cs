using System.Diagnostics;
using System.Numerics;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Mirror;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class RoomCameraTrackProbe
{
    internal static void Run(Uri endpoint)
    {
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", endpoint.AbsoluteUri);
        const string layout = "shared-camera.lvb";
        VerifyFollowBinding(layout);
        string guestLayout = layout;
        using var hostEditor = new TestGame().CreateEditor();
        using var guestEditor = new TestGame().CreateEditor();
        var host = TestGame.CreateNetworkRuntime(hostEditor, TestGame.CreateLog(), () => "Camera host");
        var guest = TestGame.CreateNetworkRuntime(guestEditor, TestGame.CreateLog(), () => "Camera guest");
        var original = new CameraKeyframe { Id = "guest-original", Time = 3, Position = new(42, 0, 0) };
        guestEditor.CameraTimeline.Keyframes.Add(original);
        Seed(hostEditor.CameraTimeline);
        try
        {
            host.Create();
            Pump(() => host.Snapshot.Invitation != null && host.SharedCamera.CanPublish, "host can publish from the room panel");
            guest.Join(host.Snapshot.Invitation!);
            Pump(() => guest.Snapshot.HasRoom, "another AAA runtime enters the room");
            host.RequestRoomCamera(publish: true, host.SharedCamera.Revision);
            Pump(() => guest.SharedCamera.CanImport && guest.SharedCamera.Revision > 0, "published track arrives at the member");
            long baseRevision = guest.SharedCamera.Revision;
            Check(ReferenceEquals(guestEditor.CameraTimeline.Keyframes.Single(), original),
                "receiving a camera revision leaves the member's editing timeline alone");

            hostEditor.CameraTimeline.Keyframes[40].Position = new(40, 7, 12);
            hostEditor.CameraTimeline.FovKeyframes[60].Fov = .92f;
            hostEditor.CameraTimeline.DofKeyframes[30].FocusDistance = 8.125f;
            Pump(() => host.SharedCamera.CanPublish, "acknowledged revision is ready for the next room edit");
            host.RequestRoomCamera(publish: true, host.SharedCamera.Revision);
            Pump(() => guest.SharedCamera.Revision > baseRevision, "motion, lens and focus updates reach the same authoritative revision");

            guest.RequestRoomCamera(publish: false, baseRevision);
            Pump(() => guest.SharedCamera.Status?.Contains("已更新") == true, "an outdated import request preserves the open timeline");
            guestLayout = "other-map.lvb";
            guest.RequestRoomCamera(publish: false, guest.SharedCamera.Revision);
            Pump(() => guest.SharedCamera.Status?.Contains("无法传输") == true, "camera content rejects a different loaded layout");
            Check(guestEditor.CameraTimeline.Keyframes.Single().Id == original.Id, "failed imports do not clear local camera keys");

            guestLayout = layout;
            guest.RequestRoomCamera(publish: false, guest.SharedCamera.Revision);
            Pump(() => guestEditor.CameraTimeline.Keyframes.Count == 180, "load action installs the room track on the controller thread");
            Check(guestEditor.CameraTimeline.Keyframes[40].Position == new Vector3(40, 7, 12) &&
                guestEditor.CameraTimeline.FovKeyframes[60].Fov == .92f &&
                guestEditor.CameraTimeline.DofKeyframes[30].FocusDistance == 8.125f,
                "the real AAA archive imports the authored motion, FOV and focus values");
            guestEditor.UndoTimelineEdit();
            Check(guestEditor.CameraTimeline.Keyframes.Single().Id == original.Id,
                "one undo restores the member's prior authored camera timeline");
        }
        finally
        {
            guest.ShutdownOnFramework();
            host.ShutdownOnFramework();
        }

        void Pump(Func<bool> condition, string label)
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < TimeSpan.FromSeconds(8))
            {
                hostEditor.Update(.012f);
                guestEditor.Update(.012f);
                host.Advance(layout, _ => false);
                guest.Advance(guestLayout, _ => false);
                if (condition()) { Check(true, label); return; }
                Thread.Sleep(12);
            }
            throw new InvalidOperationException($"{label}. Host {host.Snapshot.Status}, {host.SharedCamera}; guest {guest.Snapshot.Status}, {guest.SharedCamera}");
        }
    }

    private static void Seed(CameraTimeline camera)
    {
        for (int i = 0; i < 180; i++)
        {
            float time = i * .15f;
            camera.Keyframes.Add(new() { Id = $"motion-{i}", Time = time, Position = new(i, 3, 5), LookAt = new(i, 3, 6) });
            camera.FovKeyframes.Add(new() { Id = $"fov-{i}", Time = time, Fov = .7f + i * .001f });
            camera.DofKeyframes.Add(new() { Id = $"dof-{i}", Time = time, FocusDistance = 1 + i * .13f });
        }
    }

    private static void VerifyFollowBinding(string layout)
    {
        using var editor = new TestGame().CreateEditor();
        var binding = new ActorBinding { GameObjectId = 71, ObjectIndex = 12, Name = "Source" };
        var source = editor.AddActorWorkspaceEntry(binding);
        var role = Guid.NewGuid();
        editor.CameraTimeline.Keyframes.Add(new()
        {
            Id = "follow", FollowActorRoot = true, FollowActorBinding = binding,
            Position = Vector3.UnitY, LookAt = Vector3.UnitZ, FollowRootPosition = Vector3.One
        });
        var local = new MirrorLocalRole(1, source.Id, new(0, "Source", "Player", 71, 0, 0, 12), 71);
        var track = editor.CaptureRoomCamera(layout, new Dictionary<Guid, MirrorLocalRole> { [role] = local });
        var target = new MirrorLocalRole(3, "guest-target", new(0, "Target", "Player", 81, 0, 0, 14), 81);
        var restored = AaaSharedTimeline.ReadRoomCamera(track.Payload, layout,
            new Dictionary<Guid, MirrorLocalRole> { [role] = target }).Keyframes.Single();
        Check(restored.FollowActorBinding?.GameObjectId == 81 && restored.FollowRootPosition == Vector3.One,
            "camera follows are rebound by the room role to the receiver's local actor");
        try
        {
            AaaSharedTimeline.ReadRoomCamera(track.Payload, layout, new Dictionary<Guid, MirrorLocalRole>());
            throw new InvalidOperationException("A missing room actor should prevent importing the camera.");
        }
        catch (InvalidDataException)
        {
            Console.WriteLine("PASS a missing follow actor blocks the camera import until it is mapped");
        }
    }

    private static void Check(bool valid, string label)
    {
        if (!valid) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
