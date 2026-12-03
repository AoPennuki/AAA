#nullable enable
using System.Numerics;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class NestedRouteGroupProbe
{
    internal static void Verify()
    {
        VerifyCameraOnlyFollowSeam(30);
        VerifyCameraOnlyFollowSeam(60);
        VerifyMixedParent();
    }

    private static void VerifyCameraOnlyFollowSeam(int fps)
    {
        using var editor = ActorToolkitProbe.Create();
        editor.CameraPlaybackSpeed = 1.5f;
        editor.ActorRootPlaybackSpeed = 1.25f;
        var actor = editor.AddActorWorkspaceEntry(new() { ObjectIndex = 7, GameObjectId = 74, Name = "follow" });
        editor.ActorTimeline.Keyframes.AddRange([
            new() { Id = "start", Time = 0, Position = Vector3.Zero },
            new() { Id = "end", Time = 5f, Position = new(40, 0, 0) },
        ]);
        actor.RootTimeline.Keyframes.AddRange(editor.ActorTimeline.Keyframes);
        editor.CameraTimeline.Keyframes.AddRange(Enumerable.Range(0, 4).Select(i => new CameraKeyframe
        {
            Id = "cam" + i, Time = i * 1.5f, FollowActorRoot = true, FollowActorBinding = actor.Binding,
            Position = new(i * 2, 4, -6), LookAt = new(i * 2, 3, 0), Distance = 6, Fov = .8f
        }));
        var from = AddGroup(editor, ["camera:cam0", "camera:cam1"]);
        var to = AddGroup(editor, ["camera:cam2", "camera:cam3"]);
        var tail = editor.CameraTimeline.Keyframes[^1];
        var before = editor.SampleCameraRoutePosition(tail.Time, tail);
        bool appended = editor.CopyTimelineGroupTree(from.Id) && editor.AppendTimelineGroupTree(to.Id, editFramesPerSecond: fps);
        var lead = editor.CameraTimeline.Keyframes.FirstOrDefault(k => k.Time > tail.Time);
        var seam = lead == null ? float.PositiveInfinity :
            Vector3.Distance(before, editor.SampleCameraRoutePosition(lead.Time, lead));
        Check(appended && lead != null && lead.FollowActorRoot && lead.FollowRootPosition == Vector3.Zero &&
            lead.LookAt - lead.Position == new Vector3(0, -1, 6) && seam < .00001f &&
            Near((lead.Time - tail.Time) / 1.5f, 1f / fps) &&
            editor.ActorTimeline.Keyframes.Count == 2,
            $"camera-only group aligns its visible seam while following an untouched root track at {fps} fps: gap={seam:G6}");
    }

    private static void VerifyMixedParent()
    {
        using var editor = ActorToolkitProbe.Create();
        editor.CameraPlaybackSpeed = 1.5f;
        editor.ActorRootPlaybackSpeed = 1.25f;
        var actor = editor.AddActorWorkspaceEntry(new() { ObjectIndex = 7, GameObjectId = 74, Name = "route" });
        editor.ActorTimeline.Keyframes.AddRange([
            new() { Id = "root-a", Time = 0, Position = new(1, 2, 3) },
            new() { Id = "root-b", Time = 2.5f, Position = new(6, 2, 3) },
            new() { Id = "other-a", Time = 3.75f, Position = new(8, 2, 3) },
            new() { Id = "other-b", Time = 6.25f, Position = new(12, 2, 3) },
        ]);
        editor.CameraTimeline.Keyframes.AddRange([
            new() { Id = "camera-a", Time = 0, Position = new(1, 5, 1), LookAt = new(1, 2, 3),
                FollowActorRoot = true, FollowActorBinding = actor.Binding, FollowRootPosition = new(1, 2, 3) },
            new() { Id = "camera-b", Time = 3, Position = new(6, 5, 1), LookAt = new(6, 2, 3),
                FollowActorRoot = true, FollowActorBinding = actor.Binding, FollowRootPosition = new(6, 2, 3) },
        ]);
        string Root(string id) => TimelineKeyReference.Actor(actor.Id, "root", id);
        var rootGroup = AddGroup(editor, [Root("root-a"), Root("root-b")]);
        var cameraGroup = AddGroup(editor, ["camera:camera-a", "camera:camera-b"]);
        var otherGroup = AddGroup(editor, [Root("other-a"), Root("other-b")]);
        if (!editor.NestTimelineKeyGroups(rootGroup.Id, cameraGroup.Id) || rootGroup.ParentId is not { } parent)
            throw new InvalidOperationException("Cannot build nested root and camera fixture.");
        var original = Times(editor);
        bool refused = !editor.TransformTimelineParent(parent, 2.5f, 1) &&
            editor.TimelineParentTimingFailure == TimelineController.ParentTimingFailure.GroupOverlap;
        bool pristine = Times(editor).SequenceEqual(original) && rootGroup.ParentTimeShift == 0 && cameraGroup.ParentTimeShift == 0;
        Check(refused && pristine, $"nested route parent rejects shared-lane interval overlap: refused={refused}, unchanged={pristine}");
        if (!refused || !pristine) return;

        bool timing = editor.TransformTimelineParent(parent, .5f, .75f);
        var shift = new Vector3(20, 4, -3);
        bool translated = editor.TranslateTimelineGroup(parent, true, shift);
        var position = editor.ActorTimeline.Keyframes.Single(k => k.Id == "root-a").Position;
        var follow = editor.CameraTimeline.Keyframes.Single(k => k.Id == "camera-a").FollowRootPosition;
        var adjusted = Times(editor);
        Check(timing && translated && adjusted.SequenceEqual(new[] { .625f, 2.5f, 3.75f, 6.25f, .75f, 3f }) &&
            position == new Vector3(1, 2, 3) + shift && follow == position,
            "mixed parent adjustment scales root and camera in the director clock and moves the follow anchor with the actor");

        bool copied = editor.CopyTimelineGroupTree(rootGroup.Id);
        bool pasteCollision = !editor.PasteTimelineGroupTree(2.4f) && Times(editor).SequenceEqual(adjusted);
        bool append = editor.AppendTimelineGroupTree(otherGroup.Id, editFramesPerSecond: 30);
        var originalGroups = new[] { rootGroup.Id, cameraGroup.Id, otherGroup.Id }.ToHashSet();
        var pasted = editor.TimelineKeyGroups.Where(g => !originalGroups.Contains(g.Id)).ToArray();
        var pastedRoot = editor.ActorTimeline.Keyframes.FirstOrDefault(k => k.Time > 6.25f);
        var pastedCamera = editor.CameraTimeline.Keyframes.FirstOrDefault(k => k.Time > 3f);
        bool joined = pastedRoot != null && pastedCamera != null && pastedRoot.Position == new Vector3(12, 2, 3) &&
            pastedCamera.FollowRootPosition == pastedRoot.Position && pastedCamera.Position - pastedRoot.Position == new Vector3(0, 3, -2) &&
            Near(pastedRoot.Time / 1.25f, 5f + 1f / 30) && Near(pastedCamera.Time / 1.5f, 5f + 1f / 30);
        editor.UndoTimelineEdit();
        bool undone = Times(editor).SequenceEqual(adjusted) && editor.TimelineKeyGroups.Count == 3;
        editor.RedoTimelineEdit();
        bool redone = editor.TimelineKeyGroups.Count == 5 && pasted.All(g => editor.TimelineKeyGroups.Any(current => current.Id == g.Id));
        Check(copied && pasteCollision && append && joined && undone && redone && pasted.Length == 2 &&
            pasted.All(g => g.ParentId != null && g.ParentId != parent) && pasted[0].ParentId == pasted[1].ParentId &&
            pasted.All(g => g.ParentTimeScale == 1 && g.ParentPositionOffset == Vector3.Zero),
            $"mixed route group splice: copied={copied}, conflict={pasteCollision}, pasted={append}, seam={joined}, undo={undone}, redo={redone}");

        string file = Path.Combine(Path.GetTempPath(), $"aaa-nested-routes-{Guid.NewGuid():N}.gaaa");
        try
        {
            editor.SceneProjectPath = file;
            editor.SaveSceneProject();
            using var reopened = ActorToolkitProbe.Create();
            var otherActor = reopened.AddActorWorkspaceEntry(new() { ObjectIndex = 8, GameObjectId = 85, Name = "replacement" });
            var imported = reopened.LoadSceneProject(file, SceneProjectSections.All);
            bool stayed = Times(reopened).SequenceEqual(Times(editor)) && reopened.TimelineKeyGroups.Count == 5 &&
                reopened.TimelineKeyGroups.Single(g => g.Id == rootGroup.Id).Members.Contains(
                    TimelineKeyReference.Actor(otherActor.Id, "root", "root-a")) &&
                reopened.TimelineKeyGroups.Where(g => g.ParentId == parent).All(g =>
                    g.ParentClockRates == new TimelineParentClockRates(1.25f, null, 1.5f) &&
                    g.ParentPositionOffset == shift) &&
                reopened.CameraTimeline.Keyframes.All(k => k.FollowActorBinding?.GameObjectId == 85);
            bool resetTiming = reopened.ResetTimelineParentTiming(parent);
            bool resetPosition = reopened.ResetTimelineParentPosition(parent);
            var resetTimes = Times(reopened);
            bool reset = resetTiming && resetPosition &&
                resetTimes.Take(4).Zip(original).All(pair => Near(pair.First, pair.Second)) &&
                Near(resetTimes[6], original[4]) && Near(resetTimes[7], original[5]) &&
                reopened.ActorTimeline.Keyframes.Single(k => k.Id == "root-a").Position == new Vector3(1, 2, 3);
            Check(imported.ImportedActorCount == 1 && stayed && reset,
                $"mixed route group survives save and reopen under a new actor binding: persisted={stayed}, resetTiming={resetTiming}, resetPosition={resetPosition}, restored={reset}");
        }
        finally { File.Delete(file); }
    }

    private static TimelineKeyGroup AddGroup(TimelineController editor, string[] keys)
    {
        if (!editor.CreateTimelineKeyGroup(keys)) throw new InvalidOperationException("Cannot build route fixture group.");
        return editor.TimelineKeyGroups[^1];
    }

    private static float[] Times(TimelineController editor) =>
        editor.ActorTimeline.Keyframes.Select(k => k.Time).Concat(editor.CameraTimeline.Keyframes.Select(k => k.Time)).ToArray();

    private static bool Near(float a, float b) => MathF.Abs(a - b) < .00001f;

    private static void Check(bool pass, string message)
    {
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {message}");
        if (!pass) Environment.ExitCode = 1;
    }
}
