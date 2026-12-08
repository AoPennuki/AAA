#nullable enable
using System.Numerics;
using System.Reflection;
using Brio.Game.Actor.Appearance;
using Dalamud.Game.Config;
using Dalamud.Plugin.Services;
using TimelineRecorder.Game;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class ActorToolkitProbe
{
    private static readonly ActorBoneId Wrist = new("j_te_l", 0, ActorBoneSlot.Character);
    private static readonly Vector3 SourceOffset = new(3, 1, 4);
    private static readonly Vector3 TargetOffset = new(-2, 0, 3);

    internal static void Verify()
    {
        VerifyActorRowRemoval();
        VerifyAppearancePlayback();
        VerifyKeyUndoKeepsActorModel();
        VerifyActorProjectAndGroupUndo();
        VerifyWholeActorTrackTiming();
        VerifyWholeTrackExactCollision();
        foreach (bool allTracks in new[] { false, true })
        {
            var appearance = new Appearance();
            using var c = Create(appearance: appearance);
            var source = c.AddActorWorkspaceEntry(Binding(4));
            c.ActorTimeline.Keyframes.AddRange([
                new() { Id = "source-start", Time = 0, Position = new(8, 12, 4) },
                new() { Id = "source-end", Time = 2, Position = new(9, 14, 5), IncomingBend = new(.3f, .4f) }
            ]);
            c.SetRootPathShape(SourceOffset);
            c.ActorAnimationTimeline.Keyframes.Add(new() { Id = "source-anim", Time = .75f, ActionTimelineId = 90 });
            c.ActorAnimationTimeline.RaceKeyframes.Add(new() { Id = "source-race", Time = .25f, ModelCharaId = 21 });
            var target = c.AddActorWorkspaceEntry(Binding(6));
            c.ActorTimeline.Keyframes.Add(new() { Id = "target-old", Position = Vector3.One });
            c.ActorAnimationTimeline.Keyframes.Add(new() { Id = "target-anim", Time = .5f, ActionTimelineId = 94 });
            c.ActorAnimationTimeline.RaceKeyframes.Add(new() { Id = "target-race", Time = .25f, ModelCharaId = 12 });
            c.SetRootPathShape(TargetOffset);
            appearance.Model = 12;
            c.CameraTimeline.Keyframes.Add(new() { Id = "group-camera", Time = .5f });
            if (!c.CreateTimelineKeyGroup([TimelineKeyReference.Actor(target.Id, "root", "target-old"), "camera:group-camera"]))
                throw new InvalidOperationException("Cannot create a cross-track group fixture.");
            var color = new Vector3(.2f, .4f, .8f);
            c.SetViewportRootColor(color);
            string track = allTracks ? "actor" : "root";
            if (allTracks)
            {
                c.CopyActorTracks(source.Id);
                c.PasteActorTracks(target.Id);
                if (!c.ActorProjectStatus.StartsWith("已粘贴角色轨道", StringComparison.Ordinal))
                    throw new InvalidOperationException($"Cannot paste actor menu track: {c.ActorProjectStatus}");
            }
            else if (!c.CopyTimelineTrack(track, source.Id) || !c.PasteTimelineTrack(track, target.Id))
                throw new InvalidOperationException($"Cannot copy fixture track {track}: {c.TimelineKeyClipboardStatus}");
            var world = TimelineMath.Sample(target.RootTimeline, 1).Position;
            var expected = TimelineMath.Sample(source.RootTimeline, 1).Position;
            var racesAfterPaste = target.AnimationTimeline.RaceKeyframes.Select(key => key.Id).ToArray();
            Check(world == expected && target.RootTimeline.AuthoredPositionOffset == SourceOffset &&
                target.RootTimeline.TrajectoryColor == color && target.Binding.GameObjectId == 6 &&
                target.RootTimeline.Keyframes.Select(key => key.Id).Intersect(source.RootTimeline.Keyframes.Select(key => key.Id)).Count() == 0 &&
                target.AnimationTimeline.Keyframes.Single().ActionTimelineId == (allTracks ? 90 : 94),
                $"track paste world path and target identity, track={track}, delta={Vector3.Distance(world, expected):F4}");
            appearance.Model = 28;
            c.CameraTimeline.Keyframes.Add(new() { Id = "later-camera", Time = 3 });
            c.ActorAnimationTimeline.RaceKeyframes.Add(new() { Id = "later-race", Time = 3, ModelCharaId = 28 });
            if (!allTracks) c.ActorAnimationTimeline.Keyframes.Add(new() { Id = "later-anim", Time = 3, ActionTimelineId = 98 });
            c.UndoTimelineEdit();
            var racesAfterUndo = target.AnimationTimeline.RaceKeyframes.Select(key => key.Id).ToArray();
            Check(target.RootTimeline.AuthoredPositionOffset == TargetOffset &&
                target.RootTimeline.Keyframes.Single().Id == "target-old" && c.TimelineKeyGroups.Single().Members.Count == 2,
                $"track paste undo, track={track}");
            Check(appearance.Model == 28 && appearance.Applied == 0 &&
                c.CameraTimeline.Keyframes.Any(key => key.Id == "later-camera") &&
                (allTracks || target.AnimationTimeline.Keyframes.Any(key => key.Id == "later-anim")),
                $"track paste undo keeps later appearance and unrelated keys, track={track}, model={appearance.Model}, nativeWrites={appearance.Applied}");
            c.RedoTimelineEdit();
            var racesAfterRedo = target.AnimationTimeline.RaceKeyframes.Select(key => key.Id).ToArray();
            Check(TimelineMath.Sample(target.RootTimeline, 1).Position == expected && target.RootTimeline.TrajectoryColor == color &&
                c.TimelineKeyGroups.Count == 0 && appearance.Model == 28 && appearance.Applied == 0 &&
                c.CameraTimeline.Keyframes.Any(key => key.Id == "later-camera") &&
                (allTracks || target.AnimationTimeline.Keyframes.Any(key => key.Id == "later-anim")),
                $"track paste redo, track={track}");
            Check(racesAfterPaste.SequenceEqual(["target-race"]) &&
                racesAfterUndo.SequenceEqual(["target-race", "later-race"]) &&
                racesAfterRedo.SequenceEqual(racesAfterUndo),
                $"track paste keeps model/race keys, track={track}, pasted={string.Join(',', racesAfterPaste)}, undo={string.Join(',', racesAfterUndo)}, redo={string.Join(',', racesAfterRedo)}");
            if (allTracks)
            {
                bool applied = c.CopyTimelineTrack("race", source.Id) && c.PasteTimelineTrack("race", target.Id);
                var sample = TimelineController.SampleActorRace(target.AnimationTimeline, .25f);
                Check(applied && sample?.ModelCharaId == 21 && appearance.Model == 28 && appearance.Applied == 0,
                    $"explicit race lane paste remains available, sampled model={sample?.ModelCharaId}, native writes={appearance.Applied}");
            }
        }

        foreach (bool allActors in new[] { false, true })
        {
            using var c = Create();
            var bones = new BoneDriver();
            c.AttachActorBoneDriver(bones);
            c.AllowWorldBonePreview = true;
            var first = c.AddActorWorkspaceEntry(Binding(4));
            EditActor(3, 4);
            var second = c.AddActorWorkspaceEntry(Binding(6));
            EditActor(7, 8);
            c.SelectActorWorkspaceEntry(first.Id);
            if (allActors) c.PlayActorWorkspace(); else c.PlaySelectedActorWorkspace();
            c.Update(.5f);
            var before = bones.Last.Where(value => value.Bone == Wrist).ToDictionary(value => value.Actor.GameObjectId,
                value => value.Value.Position?.X);
            Check(c.IsActorWorkspacePlaying && before.GetValueOrDefault(4UL) == 3.5f &&
                before.GetValueOrDefault(6UL) == (allActors ? 7.5f : 100),
                $"actor pose ownership, all={allActors}, first={before.GetValueOrDefault(4UL)}, second={before.GetValueOrDefault(6UL)}");

            void EditActor(float start, float end)
            {
                var track = new ActorBoneTrack { Bone = Wrist };
                track.Keyframes.AddRange([
                    new(0, new(new(start, 0, 0), null, null)),
                    new(1, new(new(end, 0, 0), null, null))
                ]);
                c.ActorAnimationTimeline.BoneTracks.Add(track);
                if (!c.PreviewSelectedActorBone(Wrist, new(new(100, 0, 0), null, null)))
                    throw new InvalidOperationException("Cannot create a manual bone draft.");
            }
        }
    }

    private static void VerifyKeyUndoKeepsActorModel()
    {
        var appearance = new Appearance();
        var spawn = new VirtualActors();
        using var c = Create(appearance: appearance, spawn: spawn);
        var actor = c.AddActorWorkspaceEntry(Binding(80));
        c.ActorTimeline.Keyframes.Add(new() { Id = "first-root", Time = 1, Position = Vector3.One });
        c.SetActorVisibility(actor.Id, false);
        c.SetActorCurrentTime(.5f, evaluate: false);
        c.BeginTimelineEdit();
        c.AddActorKeyframeAtCurrentTime();
        c.CaptureCurrentRootToSelectedWorkspaceEntry();
        c.SetActorVisibility(actor.Id, true);
        appearance.Model = 28;
        int writes = appearance.VisibilityWrites;

        c.UndoTimelineEdit();
        bool undo = c.ActorTimeline.Keyframes.SingleOrDefault()?.Id == "first-root" &&
            ReferenceEquals(c.SelectedActorWorkspaceEntry, actor) && actor.Binding.GameObjectId == 80 &&
            actor.Visible && appearance.Visible && appearance.Model == 28 &&
            appearance.Applied == 0 && appearance.VisibilityWrites == writes;
        c.RedoTimelineEdit();
        bool redo = c.ActorTimeline.Keyframes.Count == 2 && actor.Visible && appearance.Visible &&
            appearance.Model == 28 && appearance.Applied == 0 && appearance.VisibilityWrites == writes &&
            spawn.Deleted.Count == 0;
        Check(undo && redo,
            $"key undo/redo preserve live model, visibility and virtual binding: undo={undo}, redo={redo}, appearance writes={appearance.Applied}, visibility writes={appearance.VisibilityWrites - writes}");

        c.AttachActorBoneDriver(new BoneDriver());
        c.AllowWorldBonePreview = true;
        bool added = c.AddSelectedActorBoneKey(Wrist, new(Vector3.UnitX, null, null), KeyframeInterpolationMode.Smooth);
        c.UndoTimelineEdit();
        bool poseUndo = c.ActorAnimationTimeline.BoneTracks.Count == 0;
        c.RedoTimelineEdit();
        bool poseRedo = c.ActorAnimationTimeline.BoneTracks.SingleOrDefault()?.Keyframes.Count == 1;
        Check(added && poseUndo && poseRedo && appearance.Visible && appearance.Model == 28 &&
            appearance.Applied == 0 && appearance.VisibilityWrites == writes && spawn.Deleted.Count == 0,
            $"bone key undo/redo preserve model and binding: added={added}, undo={poseUndo}, redo={poseRedo}");
    }

    private static void VerifyActorProjectAndGroupUndo()
    {
        var appearance = new Appearance();
        using var c = Create(appearance: appearance);
        var actor = c.AddActorWorkspaceEntry(Binding(4));
        var groupMember = c.AddActorWorkspaceEntry(Binding(6));
        groupMember.GroupName = "Hidden group";
        groupMember.GroupVisible = false;
        c.MoveActorsToGroup([actor.Id], groupMember.GroupName);
        c.UndoTimelineEdit();
        bool groupUndo = actor.GroupName.Length == 0 && actor.GroupVisible && appearance.Visible;
        c.RedoTimelineEdit();
        bool groupRedo = actor.GroupName == groupMember.GroupName && !actor.GroupVisible && !appearance.Visible;
        Check(groupUndo && groupRedo && appearance.Applied == 0,
            $"group undo/redo restore visibility without rewriting model: undo={groupUndo}, redo={groupRedo}, appearance writes={appearance.Applied}");

        string path = Path.Combine(Path.GetTempPath(), $"aaa-history-{Guid.NewGuid():N}.gaactor");
        try
        {
            c.SaveActorProject(actor.Id, path);
            appearance.Model = 28;
            c.ImportActorProject(actor.Id, path);
            bool imported = appearance.Model == 12;
            c.UndoTimelineEdit();
            bool undo = appearance.Model == 28;
            c.RedoTimelineEdit();
            bool redo = appearance.Model == 12;
            Check(imported && undo && redo,
                $"explicit actor project import still restores appearance on undo/redo: imported={imported}, undo={undo}, redo={redo}");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void VerifyAppearancePlayback()
    {
        const float rate = 1.35f;
        var appearance = new Appearance { EmulateRedraw = true };
        var animation = new AppearanceMotionDriver();
        using var c = Create(appearance: appearance, animation: animation);
        var actor = c.AddActorWorkspaceEntry(Binding(8));
        c.ActorAnimationPlaybackSpeed = .5f;
        c.ManualActorAnimationFrame.ActionTimelineId = 42;
        c.ManualActorAnimationFrame.Speed = rate;
        bool started = c.PlayManualActorAnimationLoop();
        bool changed = c.ApplyManualAppearance(new() { ModelCharaId = appearance.Model }, AppearanceImportOptions.Equipment);
        animation.ClearModel();
        appearance.FinishRedraw(actor.Binding);
        bool restored = animation.Live is { ActionTimelineId: 42, Speed: rate };
        int starts = animation.Starts;
        animation.EndCurrentAction();
        c.Update(.3f);
        bool stillLoops = animation.Starts == starts + 1 && animation.Live is { ActionTimelineId: 42, Speed: rate };
        Check(started && changed && restored && stillLoops,
            $"appearance redraw preserves live rate and actor loop: restored={restored}, loops={stillLoops}");

        string path = Path.Combine(Path.GetTempPath(), $"aaa-appearance-motion-{Guid.NewGuid():N}.chara");
        try
        {
            File.WriteAllText(path, "{\"ModelType\":12}");
            bool imported = c.ImportCharacterAppearance(path, AppearanceImportOptions.Equipment);
            animation.ClearModel();
            appearance.FinishRedraw(actor.Binding);
            c.PausePlayback();
            bool changedPaused = c.ApplyManualAppearance(new() { ModelCharaId = appearance.Model }, AppearanceImportOptions.Equipment);
            animation.ClearModel();
            appearance.FinishRedraw(actor.Binding);
            bool paused = c.IsPlaybackPaused && animation.Live is { ActionTimelineId: 42, Speed: 0 };
            c.PlayDirector();
            bool resumed = animation.Live is { ActionTimelineId: 42, Speed: rate };
            Check(imported && changedPaused && paused && resumed,
                $"appearance import and redraw preserve pause and original resume rate: imported={imported}, paused={paused}, resumed={resumed}");

            c.ApplyManualAppearance(new() { ModelCharaId = appearance.Model }, AppearanceImportOptions.Equipment);
            c.StopAllAndResetActorAnimation();
            animation.ClearModel();
            int afterStop = animation.Starts;
            appearance.FinishRedraw(actor.Binding);
            Check(animation.Starts == afterStop,
                $"explicit reset during appearance redraw does not restart the old action: before={afterStop}, after={animation.Starts}");
        }
        finally { File.Delete(path); }
    }

    private sealed class AppearanceMotionDriver : IActorAnimationDriver
    {
        private float? savedRate;
        internal ActorAnimationKeyframe? Live { get; private set; }
        internal int Starts { get; private set; }
        public string Status => "";
        internal void ClearModel() => Live = null;
        internal void EndCurrentAction() { if (Live is { } motion) motion.ActionTimelineId = 0; }
        public bool TryRead(ActorBinding binding, out ActorAnimationKeyframe frame)
        {
            frame = Live ?? new();
            return Live != null;
        }
        public bool TryReadAll(ActorBinding binding, out IReadOnlyList<ActorAnimationKeyframe> frames)
        {
            frames = Live is { } active ? [active] : [];
            return true;
        }
        public bool TryReadForModelRedraw(ActorBinding binding, out IReadOnlyList<ActorAnimationKeyframe> frames)
        {
            frames = Live is { } active
                ? [new() { Slot = active.Slot, ActionTimelineId = active.ActionTimelineId, Speed = savedRate ?? active.Speed }] : [];
            return true;
        }
        public bool TryReadPlaybackSample(ActorBinding binding, uint slot, out AnimationPlaybackSample frame)
        {
            frame = new(Live?.ActionTimelineId ?? 0, 0, Live?.ActionTimelineId > 0, Live?.Speed ?? 1, slot);
            return true;
        }
        public bool TryApply(ActorBinding binding, ActorAnimationKeyframe frame)
        {
            Starts++;
            Live = new() { Slot = frame.Slot, ActionTimelineId = frame.ActionTimelineId, Speed = frame.Speed };
            return true;
        }
        public bool TryPause(ActorBinding binding)
        {
            if (Live is not { } active) return false;
            savedRate ??= active.Speed;
            active.Speed = 0;
            return true;
        }
        public bool TryResume(ActorBinding binding)
        {
            if (savedRate is not { } rate) return false;
            if (Live is { } active) active.Speed = rate;
            savedRate = null;
            return true;
        }
        public bool TryApplyOverallSpeed(ActorBinding binding, float speed)
        {
            if (Live is { } active) active.Speed = speed;
            return true;
        }
        public bool TryApplySpeed(ActorBinding binding, uint slot, float speed) => TryApplyOverallSpeed(binding, speed);
        public bool TryReset(ActorBinding binding) { ResetAll(); return true; }
        public void ResetAll() { Live = null; savedRate = null; }
    }

    private static void VerifyWholeActorTrackTiming()
    {
        using var c = Create(new CameraHandoffProbe.RecordingRoot());
        c.ActorRootPlaybackSpeed = 1.3f;
        c.ActorAnimationPlaybackSpeed = .7f;
        var source = c.AddActorWorkspaceEntry(Binding(7));
        float[] rootTimes = [.27f, MathF.BitDecrement(2f), 2f, 4.81f];
        c.ActorTimeline.Keyframes.AddRange(rootTimes.Select((time, i) => new ActorRootKeyframe
        {
            Id = $"root-{i}", Time = time, Position = new(i, 1, 2),
            Interpolation = i == 2 ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth
        }));
        float[] actionTimes = [.51f, .51f, 2.741f];
        c.ActorAnimationTimeline.Keyframes.AddRange(actionTimes.Select((time, i) => new ActorAnimationKeyframe
        {
            Id = $"action-{i}", Time = time, Slot = 0, Blend = i == 1, ActionTimelineId = (ushort)(90 + i)
        }));
        float[][] takeTimes = [[.2f, .31f], [2.47f, 2.96f]];
        for (int i = 0; i < takeTimes.Length; i++)
        {
            var track = new ActorBoneTrack { Bone = Wrist, RenderedCapture = true, RenderedTakeId = $"take-{i}" };
            foreach (float time in takeTimes[i])
                track.Keyframes.Add(new(time, new(new(time, 1, 2), null, null)));
            c.ActorAnimationTimeline.BoneTracks.Add(track);
            c.ActorAnimationTimeline.RenderedBoneTakes.Add(new(track.RenderedTakeId, takeTimes[i][0] - .1f, takeTimes[i][^1] + .1f));
        }
        c.SetRootPathShape(new(17, 1, 2));
        c.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        var target = c.AddActorWorkspaceEntry(Binding(8));
        c.ActorTimeline.Keyframes.Add(new() { Id = "before", Time = 3, Position = new(-1, 0, 0) });
        c.ActorAnimationTimeline.RaceKeyframes.Add(new() { Id = "target-race", Time = 0, ModelCharaId = 23 });
        c.CaptureCurrentEditorsToSelectedWorkspaceEntry();

        c.CopyActorTracks(source.Id);
        c.PasteActorTracks(target.Id);
        bool pasted = c.ActorProjectStatus.StartsWith("已粘贴角色轨道", StringComparison.Ordinal);
        bool root = target.RootTimeline.Keyframes.Select(key => key.Time).SequenceEqual(rootTimes) &&
            target.RootTimeline.AuthoredPositionOffset == source.RootTimeline.AuthoredPositionOffset &&
            TimelineMath.Sample(target.RootTimeline, MathF.BitDecrement(2f)).Position == TimelineMath.Sample(source.RootTimeline, MathF.BitDecrement(2f)).Position;
        bool animation = target.AnimationTimeline.Keyframes.Select(frame => frame.Time).SequenceEqual(actionTimes) &&
            target.AnimationTimeline.Keyframes.Count(frame => frame.Blend) == 1 &&
            target.AnimationTimeline.RaceKeyframes.Single().Id == "target-race";
        var ranges = target.AnimationTimeline.RenderedBoneTakes.OrderBy(take => take.StartTime).ToArray();
        bool take = ranges.Length == 2 && ranges.Zip(source.AnimationTimeline.RenderedBoneTakes).All(pair =>
            pair.First.Id != pair.Second.Id && pair.First.StartTime == pair.Second.StartTime && pair.First.EndTime == pair.Second.EndTime) &&
            ranges.Select((range, index) => target.AnimationTimeline.BoneTracks
                .Single(track => track.RenderedTakeId == range.Id).Keyframes.Select(frame => frame.Time).SequenceEqual(takeTimes[index])).All(match => match);
        if (pasted) c.UndoTimelineEdit();
        bool undo = target.RootTimeline.Keyframes.Count == 1 && target.RootTimeline.Keyframes[0].Id == "before" &&
            target.AnimationTimeline.RenderedBoneTakes.Count == 0;
        if (pasted) c.RedoTimelineEdit();
        bool redo = target.RootTimeline.Keyframes.Select(key => key.Time).SequenceEqual(rootTimes) &&
            target.AnimationTimeline.RenderedBoneTakes.Select(range => range.Id).Order().SequenceEqual(ranges.Select(range => range.Id).Order());
        Check(pasted && root && animation && take && undo && redo,
            $"actor whole-track paste keeps precise root, animation and Take times: pasted={pasted}, root={root}, animation={animation}, take={take}, undo={undo}, redo={redo}");
        c.ActorRootPlaybackSpeed = .8f;
        c.ActorAnimationPlaybackSpeed = 1.1f;
        c.PasteActorTracks(target.Id);
        float cut = (float)(2.0 * .8f / 1.3f);
        bool scaledRoot = target.RootTimeline.Keyframes[1].Time == MathF.BitDecrement(cut) && target.RootTimeline.Keyframes[2].Time == cut;
        bool scaledAction = target.AnimationTimeline.Keyframes.Select(key => key.Time)
            .SequenceEqual(actionTimes.Select(time => (float)((double)time * 1.1f / .7f)));
        bool scaledTakes = target.AnimationTimeline.RenderedBoneTakes.Count == 2 &&
            target.AnimationTimeline.RenderedBoneTakes.OrderBy(range => range.StartTime).Zip(ranges).All(pair =>
                pair.First.StartTime == (float)((double)pair.Second.StartTime * 1.1f / .7f) &&
                pair.First.EndTime == (float)((double)pair.Second.EndTime * 1.1f / .7f));
        Check(c.ActorProjectStatus.StartsWith("已粘贴角色轨道", StringComparison.Ordinal) && scaledRoot && scaledAction && scaledTakes,
            $"actor whole-track paste at new rates keeps absolute scene timing: root={scaledRoot}, action={scaledAction}, takes={scaledTakes}, status={c.ActorProjectStatus}");
    }

    private static void VerifyWholeTrackExactCollision()
    {
        using var controller = Create();
        controller.ActorRootPlaybackSpeed = .75f;
        var source = controller.AddActorWorkspaceEntry(Binding(7));
        controller.ActorTimeline.Keyframes.AddRange([
            new() { Id = "a", Time = MathF.BitDecrement(2f), Position = Vector3.UnitY },
            new() { Id = "b", Time = 2f, Position = Vector3.UnitZ }
        ]);
        var target = controller.AddActorWorkspaceEntry(Binding(8));
        controller.ActorTimeline.Keyframes.Add(new() { Id = "target", Time = 1f, Position = Vector3.UnitX });
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        bool copied = controller.CopyTimelineTrack("root", source.Id);
        controller.ActorRootPlaybackSpeed = .9f;
        bool rejected = !controller.PasteTimelineTrack("root", target.Id) &&
            controller.TimelineKeyClipboardStatus.Contains("重叠", StringComparison.Ordinal);
        bool untouched = target.RootTimeline.Keyframes.Count == 1 && target.RootTimeline.Keyframes[0].Id == "target" &&
            controller.ActorTimeline.Keyframes.Count == 1 && controller.ActorTimeline.Keyframes[0].Position == Vector3.UnitX;
        Check(copied && rejected && untouched,
            $"whole-track paste rejects a same-time collision between independent smooth keys atomically: copied={copied}, rejected={rejected}, unchanged={untouched}");
    }

    private static ActorBinding Binding(ushort id) => new() { ObjectIndex = id, GameObjectId = id, Name = $"fixture-{id}" };

    private static void Check(bool passed, string evidence)
    {
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {evidence}");
        if (!passed) Environment.ExitCode = 1;
    }

    internal static TimelineController Create(IActorRootDriver? root = null, IActorAppearanceDriver? appearance = null,
        IActorSpawnDriver? spawn = null, IActorAnimationDriver? animation = null) =>
        new(Stub<ICameraDriver>(), root ?? Stub<IActorRootDriver>(), animation ?? Stub<IActorAnimationDriver>(), Stub<IActorGazeDriver>(),
            Stub<ICameraDofDriver>(), Stub<IActorVfxDriver>(), Path.GetTempPath(), Stub<IPluginLog>(),
            new NativeEyeDriver(Stub<IClientState>(), Stub<IGameConfig>()), actorSpawnDriver: spawn, appearanceDriver: appearance);

    private static void VerifyActorRowRemoval()
    {
        var spawn = new VirtualActors();
        using var editor = Create(spawn: spawn);
        var owned = editor.AddActorWorkspaceEntry(Binding(80));
        var mirror = editor.AddActorWorkspaceEntry(Binding(82));
        var active = editor.AddActorWorkspaceEntry(Binding(90));
        editor.ActorTimeline.Keyframes.Add(new() { Id = "kept-root", Position = Vector3.One });
        var output = editor.CreateMirrorActorOutput(mirror);

        bool mirrorProtected = output.TryReserveTarget() && !editor.TryRemoveActorWorkspaceEntry(mirror.Id);
        bool ownedRemoved = editor.TryRemoveActorWorkspaceEntry(owned.Id) &&
            editor.ActorWorkspaceEntries.SequenceEqual([mirror, active]) && spawn.Deleted.SequenceEqual([80UL]);
        bool keptSelection = editor.SelectedActorWorkspaceEntry == active &&
            editor.ActorTimeline.Keyframes.SingleOrDefault()?.Id == "kept-root";
        bool nativeBindingRemoved = editor.TryRemoveActorWorkspaceEntry(active.Id) &&
            editor.ActorWorkspaceEntries.SequenceEqual([mirror]) && spawn.Deleted.SequenceEqual([80UL]);
        Check(mirrorProtected && ownedRemoved && keptSelection && nativeBindingRemoved,
            $"actor row removal removes only its entry, preserves selected edits, protects live mirrors, and despawns only owned virtual actors: {mirrorProtected}, {ownedRemoved}, {keptSelection}, {nativeBindingRemoved}");
        output.ReleaseTargetReservation();
    }

    internal static void VerifyMirrorClearProtection()
    {
        var spawn = new VirtualActors();
        using var editor = Create(spawn: spawn);
        var plain = editor.AddActorWorkspaceEntry(new() { GameObjectId = 80, ObjectIndex = 80, Name = "Ordinary" });
        var mirrored = editor.AddActorWorkspaceEntry(new() { GameObjectId = 82, ObjectIndex = 82, Name = "Target" });
        var output = editor.CreateMirrorActorOutput(mirrored);
        bool reserved = output.TryReserveTarget() && editor.RenameActorWorkspaceEntry(mirrored.Id, "同步进来的演员");
        editor.ClearActorWorkspaceEntries();
        bool preserved = editor.ActorWorkspaceEntries.SequenceEqual([mirrored]) &&
            editor.SelectedActorWorkspaceEntry == mirrored && mirrored.DisplayName == "同步进来的演员" &&
            spawn.Deleted.SequenceEqual([plain.Binding.GameObjectId]);
        output.ReleaseTargetReservation();
        editor.ClearActorWorkspaceEntries();
        bool released = editor.ActorWorkspaceEntries.Count == 0 && spawn.Deleted.SequenceEqual([80UL, 82UL]);
        Console.WriteLine($"{(reserved && preserved && released ? "PASS" : "FAIL")} bulk clear protects attached mirror, preserves name and allows deletion after releasing: {reserved}, {preserved}, {released}");
        if (!reserved || !preserved || !released) Environment.ExitCode = 1;
    }

    private sealed class VirtualActors : IActorSpawnDriver
    {
        internal List<ulong> Deleted { get; } = [];
        public string Status => "";
        public bool CanSpawn => true;
        public bool Owns(ActorBinding actor) => actor.GameObjectId is 80 or 82;
        public bool TryClone(ActorBinding? source, out ActorBinding created)
        {
            created = new();
            return false;
        }
        public bool TryDelete(ActorBinding actor)
        {
            Deleted.Add(actor.GameObjectId);
            return true;
        }
        public void Update() { }
        public void Dispose() { }
    }

    private static T Stub<T>() where T : class => DispatchProxy.Create<T, RootSourceProbe.NullProxy>();

    private sealed class Appearance : IActorAppearanceDriver
    {
        internal int Model { get; set; } = 12;
        internal int Applied { get; private set; }
        internal int VisibilityWrites { get; private set; }
        internal bool Visible { get; private set; } = true;
        public bool TrySetVisible(ActorBinding actor, bool visible)
        {
            Visible = visible;
            VisibilityWrites++;
            return true;
        }
        public string Status => "";
        internal bool EmulateRedraw { get; init; }
        private bool redrawing;
        public bool IsRedrawing(ActorBinding actor) => redrawing;
        public event Action<ActorBinding>? ModelRedrawn;
        internal void FinishRedraw(ActorBinding actor)
        {
            redrawing = false;
            ModelRedrawn?.Invoke(actor);
        }
        public bool TryRead(ActorBinding actor, out ActorAppearance appearance)
        {
            appearance = new() { ModelCharaId = Model };
            return true;
        }
        public bool TryApply(ActorBinding actor, ActorAppearance appearance, AppearanceImportOptions options, bool temporary = false)
        {
            Model = appearance.ModelCharaId;
            redrawing = EmulateRedraw;
            Applied++;
            return true;
        }
        public void Reset(ActorBinding actor, bool temporaryOnly = false) { }
        public void ResetAll(bool temporaryOnly = false) { }
        public void Update() { }
        public void Dispose() { }
    }

    private sealed class BoneDriver : IActorBoneDriver
    {
        public bool AllowWorldPreview { get; set; }
        public bool IsGPose => false;
        public string Status => "";
        internal ActorBonePreview[] Last { get; private set; } = [];
        public IReadOnlyList<ActorBoneId> ListBones(ActorBinding binding) => [Wrist];
        public bool TryRead(ActorBinding binding, ActorBoneId bone, out ActorBoneAdjustment value)
        {
            value = new(Vector3.Zero, Quaternion.Identity, Vector3.One);
            return bone == Wrist;
        }
        public bool TryReadRest(ActorBinding binding, ActorBoneId bone, out ActorBoneId match, out ActorBoneAdjustment value)
        {
            match = bone;
            return TryRead(binding, bone, out value);
        }
        public bool ReadOverlay(ActorBinding binding, ActorBoneId? bone, List<ActorBoneMarker>? markers, out ActorBoneGizmoFrame? frame)
        {
            frame = null;
            return false;
        }
        public void Publish(ActorBonePreview[] preview) => Last = preview;
        public void Dispose() { }
    }
}
