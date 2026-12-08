using System.Numerics;
using System.Runtime.InteropServices;
using Brio.Files;
using Brio.Game.Actor.Appearance;
using Brio.Resources;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using HMSync.Services;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;
using MountSheet = Lumina.Excel.Sheets.Mount;

internal static unsafe partial class RoomNativeIdentityProbe
{
    private static Character* mountChildren;
    private static DrawObject* mountModels;
    private static float[] mountSpeeds = [];
    private static int[] mountRequests = [];
    private static int[] mountTimelineWrites = [];

    private static void CheckRemoteMountPlayback(LocalRoomEntityDriver driver, ActorBinding first, ActorBinding second,
        GameObjectManager* table, string sqpack)
    {
        using var data = new Lumina.GameData(sqpack, new()
        {
            CacheFileResources = false,
            DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified
        });
        GameDataProvider.Initialize(data);
        var mounts = data.Excel.GetSheet<MountSheet>()!.Where(row => row.RowId is > 0 and <= (uint)short.MaxValue &&
            row.ModelChara.RowId != 0).Take(3).Select(row => (ushort)row.RowId).ToArray();
        ushort[] animations = [LocomotionData.MntIdle, LocomotionData.FlyUp];
        Check(mounts.Length == 3 && animations.All(id => data.Excel.GetSheet<Lumina.Excel.Sheets.ActionTimeline>()!
            .TryGetRow(id, out var row) && data.FileExists($"chara/action/{row.Key.ExtractText()}.tmb")),
            "read mount IDs and ground and flight timelines from the installed game assets");

        Character* children = stackalloc Character[2];
        DrawObject* models = stackalloc DrawObject[3];
        var virtualTable = new GameObject.GameObjectVirtualTable { EnableDraw = &Draw };
        for (var i = 0; i < 3; i++) models[i] = new() { LoadState = 3, IsVisible = true };
        for (var i = 0; i < 2; i++)
        {
            children[i] = default;
            children[i].GameObject.ObjectKind = ObjectKind.Mount;
            children[i].GameObject.VirtualTable = &virtualTable;
            testCarriers[i].Character.Mount.OwnerObject = &testCarriers[i].Character;
        }
        mountChildren = children;
        mountModels = models;
        mountSpeeds = [1f, 1f];
        mountRequests = new int[2];
        mountTimelineWrites = new int[2];
        var entries = new (InteropGenerator.Runtime.Address Address, nint Hook)[]
        {
            (MountContainer.Addresses.CreateAndSetupMount,
                (nint)(delegate* unmanaged<MountContainer*, short, uint, uint, uint, byte, byte, byte, void>)&CreateFixtureMount),
            (Character.Addresses.GetParentCharacter, (nint)(delegate* unmanaged<Character*, Character*>)&MountParent),
            (ActionTimelineSequencer.Addresses.GetSlotSpeed, (nint)(delegate* unmanaged<ActionTimelineSequencer*, uint, float>)&MountSpeed),
            (ActionTimelineSequencer.Addresses.SetSlotSpeed, (nint)(delegate* unmanaged<ActionTimelineSequencer*, uint, float, void>)&WriteMountSpeed),
            (ActionTimelineSequencer.Addresses.SetSlotTimeline,
                (nint)(delegate* unmanaged<ActionTimelineSequencer*, uint, ushort, void>)&WriteMountTimeline)
        };
        Check(entries.All(entry => entry.Address.Value == 0), "mount SDK functions start with fixture-owned callbacks");
        foreach (var entry in entries) entry.Address.Value = entry.Hook;
        var nativeRider = &testCarriers[0].Character;
        var originalRiderDraw = nativeRider->GameObject.DrawObject;
        try
        {
            var game = new TestGame();
            game.OwnForNetworkTest(first.GameObjectId);
            game.OwnForNetworkTest(second.GameObjectId);
            using var editor = game.CreateEditor();
            editor.LocalRoomEntities = driver;
            var time = new MountClock();
            var riderA = editor.CreateMirrorActorOutput(editor.AddActorWorkspaceEntry(first), _ => true, time);
            var riderB = editor.CreateMirrorActorOutput(editor.AddActorWorkspaceEntry(second), _ => true, time);
            var appearance = new ActorAppearanceArchive { Character = new AnamnesisCharaFile { Race = Races.Hyur } };
            Check(riderA.TryBeginProfile(appearance) && riderB.TryBeginProfile(appearance), "mount fixture binds two separate native receivers");
            var a = new ActorMountFrame(mounts[0], animations[0], .75f);
            var b = new ActorMountFrame(mounts[1], animations[1], 1.5f);
            var dismounted = new ActorMountFrame(0, 0, 1);
            var position = new Vector3(20, 7, -9);
            driver.SetRemotePresentationVisibility(first, false);
            driver.SetRemotePresentationVisibility(second, true);
            testCarriers[0].Character.Mount.OwnerObject = null;
            Apply(riderA, dismounted, 60);
            Check(game.AppliedActions[first.GameObjectId] == 60 && mountRequests[0] == 0,
                "an unmounted rider with no initialized mount owner starts its animation immediately");
            testCarriers[0].Character.Mount.OwnerObject = &testCarriers[0].Character;
            models[0].LoadState = 1;
            Apply(riderA, a, 61);
            Apply(riderA, a, 61);
            Check(game.Roots[first.GameObjectId] == position && driver.ReadMountFrame(first) == null &&
                mountRequests[0] == 1 && mountTimelineWrites[0] == 0 && MountHidden(0),
                "a hidden recipient stays hidden even when its native mount is created before the renderer is ready");
            Apply(riderB, b, 62);
            Apply(riderB, b, 62);
            models[0].LoadState = 3;
            Apply(riderA, a, 61);
            Check(driver.ReadMountFrame(first) == a && driver.ReadMountFrame(second) == b &&
                game.AppliedActions[first.GameObjectId] == 61 && game.AppliedActions[second.GameObjectId] == 62 &&
                MountHidden(0) && !MountHidden(1),
                "a hidden rider and a visible rider keep independent native mount clips and visibility");

            driver.SetRemotePresentationVisibility(first, true);
            Check(!MountHidden(0) && !MountHidden(1) && mountRequests[0] == 1,
                "revealing a mounted rider reveals its existing child without a new summon");
            driver.SetRemotePresentationVisibility(first, false);
            Check(MountHidden(0) && !MountHidden(1), "hiding a remote mount does not touch another rider");

            children[0].GameObject.DrawObject = &models[2];
            children[0].Timeline.TimelineSequencer.TimelineIds[0] = 0;
            mountSpeeds[0] = 1;
            Apply(riderA, a, 61);
            Check(driver.ReadMountFrame(first) == a && driver.ReadMountFrame(second) == b && mountTimelineWrites[0] == 2,
                "the same mount snapshot restores the child animation after redraw without changing the other rider");

            table->Objects.IndexSorted[first.ObjectIndex] = default;
            Check(!driver.TryApplyMountFrame(first, dismounted) && mountRequests[0] == 1,
                "a carrier without global registration cannot issue a dismount");
            table->Objects.IndexSorted[first.ObjectIndex] = &testCarriers[0].Character.GameObject;
            testCarriers[0].Character.Mount.MountObject = &children[1];
            Check(!driver.TryApplyMountFrame(first, dismounted) && mountRequests[0] == 1 &&
                driver.ReadMountFrame(second) == b, "a foreign mount link cannot issue native requests or affect its owner");
            driver.SetRemotePresentationVisibility(first, true);
            driver.Update(first);
            driver.SetRemotePresentationVisibility(first, false);
            Check(!MountHidden(1) && models[1].OutlineColor != LocalRoomEntityDriver.ModelOutline.SelectionColor,
                "a foreign mount link cannot change the actual rider's visibility or selection outline");
            testCarriers[0].Character.Mount.MountObject = &children[0];

            var switched = new ActorMountFrame(mounts[2], animations[1], .5f);
            Apply(riderA, switched, 63);
            Check(mountRequests[0] == 2 && driver.ReadMountFrame(first)?.Id == 0, "native mount switch releases the previous child first");
            Apply(riderA, switched, 63);
            Apply(riderA, switched, 63);
            Check(mountRequests[0] == 3 && driver.ReadMountFrame(first) == switched && driver.ReadMountFrame(second) == b,
                "switching acquires the new child and applies its received animation and speed");
            Apply(riderA, dismounted, 64);
            Apply(riderA, dismounted, 64);
            Check(driver.ReadMountFrame(first) == dismounted && game.AppliedActions[first.GameObjectId] == 64 &&
                driver.ReadMountFrame(second) == b, "explicit dismount clears only its native rider and resumes the rider clip");

            int beforeRecovery = mountRequests[0];
            Apply(riderA, a, 65);
            Apply(riderA, a, 65);
            ClearGameMount(nativeRider);
            Apply(riderA, a, 65);
            Apply(riderA, a, 65);
            ClearGameMount(nativeRider);
            Apply(riderA, a, 65);
            Check(driver.ReadMountFrame(first) == dismounted && mountRequests[0] == beforeRecovery + 2,
                "the same rider model bounds native requests for one mount");

            var replacedRiderDraw = *originalRiderDraw;
            replacedRiderDraw.LoadState = 1;
            nativeRider->GameObject.DrawObject = &replacedRiderDraw;
            long? originalRevision = driver.ReadRemoteModelRevision(second);
            driver.Update(null);
            Check(!driver.TryApplyMountFrame(first, a) && mountRequests[0] == beforeRecovery + 2,
                "a replacement rider model cannot receive mount requests before it is ready");
            replacedRiderDraw.LoadState = 3;
            driver.Update(null);
            driver.Update(null);
            Apply(riderA, a, 65);
            Apply(riderA, a, 65);
            Check(driver.ReadMountFrame(first) == a && game.AppliedActions[first.GameObjectId] == 65 &&
                mountRequests[0] == beforeRecovery + 3 && driver.ReadMountFrame(second) == b &&
                driver.ReadRemoteModelRevision(second) == originalRevision,
                "a replacement rider model recovers the same mount and rider clips without changing another role");

            ClearGameMount(nativeRider);
            Apply(riderA, a, 65);
            Apply(riderA, a, 65);
            ClearGameMount(nativeRider);
            Apply(riderA, dismounted, 66);
            Apply(riderA, a, 65);
            Apply(riderA, a, 65);
            Check(driver.ReadMountFrame(first) == a && mountRequests[0] == beforeRecovery + 5,
                "an already-dismounted frame starts a fresh bounded request budget for the same mount");
            riderA.Release();
            riderB.Release();
            Check(testCarriers[1].Character.Mount.MountObject == null && mountRequests[1] == 2,
                "releasing the remote receiver requests cleanup of its mount");

            void Apply(TimelineRecorder.Recording.TimelineController.MirrorActorOutput output, ActorMountFrame mount, ushort riderClip)
            {
                time.Tick += 100;
                Check(output.TryApplyState(new ActorRootKeyframe { Position = position }, [new() { ActionTimelineId = riderClip }],
                    true, [], null, null, [], null, 0, allowPartial: true, mount: mount), "apply remote mount frame");
            }

            bool MountHidden(int index) => (children[index].GameObject.RenderFlags & VisibilityFlags.Model) != 0;
        }
        finally
        {
            nativeRider->GameObject.DrawObject = originalRiderDraw;
            table->Objects.IndexSorted[first.ObjectIndex] = &testCarriers[0].Character.GameObject;
            for (var i = 0; i < 2; i++)
            {
                testCarriers[i].Character.Mount.MountObject = null;
                testCarriers[i].Character.Mount.MountId = 0;
                testCarriers[i].Character.Mode = CharacterModes.Normal;
            }
            driver.SetRemotePresentationVisibility(first, true);
            driver.Update(null);
            driver.Update(null);
            mountChildren = null;
            mountModels = null;
            foreach (var entry in entries) entry.Address.Value = 0;
        }
    }

    private static void ClearGameMount(Character* rider)
    {
        rider->Mount.MountObject = null;
        rider->Mount.MountId = 0;
        rider->Mode = CharacterModes.Normal;
    }

    [UnmanagedCallersOnly]
    private static void CreateFixtureMount(MountContainer* container, short mount, uint _, uint __, uint ___, byte ____, byte _____, byte ______)
    {
        int owner = container->OwnerObject == &testCarriers[0].Character ? 0 : 1;
        mountRequests[owner]++;
        container->MountId = (ushort)mount;
        container->MountObject = mount == 0 ? null : &mountChildren[owner];
        mountChildren[owner].GameObject.DrawObject = mount == 0 ? null : &mountModels[owner];
        mountChildren[owner].Timeline.TimelineSequencer.TimelineIds[0] = 0;
        mountSpeeds[owner] = 1;
    }

    [UnmanagedCallersOnly]
    private static Character* MountParent(Character* child) =>
        child == &mountChildren[0] ? &testCarriers[0].Character : &testCarriers[1].Character;

    private static int MountIndex(ActionTimelineSequencer* sequence) =>
        sequence == &mountChildren[0].Timeline.TimelineSequencer ? 0 : 1;

    [UnmanagedCallersOnly]
    private static float MountSpeed(ActionTimelineSequencer* sequence, uint slot) => mountSpeeds[MountIndex(sequence)];

    [UnmanagedCallersOnly]
    private static void WriteMountSpeed(ActionTimelineSequencer* sequence, uint slot, float speed) =>
        mountSpeeds[MountIndex(sequence)] = speed;

    [UnmanagedCallersOnly]
    private static void WriteMountTimeline(ActionTimelineSequencer* sequence, uint slot, ushort clip)
    {
        sequence->TimelineIds[(int)slot] = clip;
        mountTimelineWrites[MountIndex(sequence)]++;
    }

    private sealed class MountClock : TimeProvider
    {
        internal long Tick { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Tick;
    }
}
