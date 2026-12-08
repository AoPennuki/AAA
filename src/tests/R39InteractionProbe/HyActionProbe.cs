using System.Numerics;
using System.Reflection;
using System.Text.Json;
using AaaP2p;
using Brio.Files;
using Brio.Game.Actor.Appearance;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TimelineRecorder.Game;
using TimelineRecorder.Game.Hyperborea;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;
using HMSync.Services;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

internal static class HyActionProbe
{
    internal static unsafe void Verify(string sqpack)
    {
        var f = new GameFramework[1];
        fixed (GameFramework* host = f)
        {
            Require(!LocalGameTransport.IsDetached(null), "missing native framework fails closed");
            Require(LocalGameTransport.IsDetached(host), "detached framework");
            host->IsNetworkModuleInitialized = true;
            Require(!LocalGameTransport.IsDetached(host), "initialized transport fails closed");
        }
        Console.WriteLine("PASS the local-action transport guard rejects missing and initialized network state.");

        // HY scene isolation owns its own session; opcode profiles are pinned per client build and
        // an unknown build must not guess, so the gate is a clear status instead of a silent desync.
        Require(HySceneIsolation.ProfileFor("2026.11.03.0000.0000") == new HySceneIsolation.Profile(872, 169, 146),
            "CN 7.58 opcode profile");
        Require(HySceneIsolation.ProfileFor("2026.11.25.0000.0000") == new HySceneIsolation.Profile(134, 798, 846),
            "CN 7.59 opcode profile");
        Require(HySceneIsolation.ProfileFor("2026.11.19.0000.0000") == null && HySceneIsolation.ProfileFor(null) == null,
            "unknown client builds fail closed instead of reusing another profile");
        Console.WriteLine("PASS HY isolation pins the CN 7.58/7.59 opcode profiles and rejects unknown builds.");

        var settings = HyMotionSettings.Default;
        Require(settings is { GroundSpeed: 1, AirSpeed: 1, IsValid: true } &&
            !(settings with { AirSpeed = float.NaN }).IsValid, "native movement defaults to the game's unscaled speeds");
        var start = new Vector3(-5, 6, 10);
        var middle = new Vector3(-5, 8, 12.5f);
        var end = new Vector3(-5, 6, 15);
        Console.WriteLine("PASS game-default speed multipliers and finite limits.");
        Require(!HyForcedFlight.IsSecondPress(null, 500) && !HyForcedFlight.IsSecondPress(500, 500) &&
            HyForcedFlight.IsSecondPress(500, 750) && !HyForcedFlight.IsSecondPress(500, 951),
            "takeoff requires a second press in the double-tap window");
        var grounded = new Vector3(11.76f, 0, 0);
        var halfInertia = HyJumpMotion.InertiaStep(grounded, 11.76f, 1f);
        Require(MathF.Abs(halfInertia.X - 11.76f * (10.76f / 11.76f)) < 1e-4f &&
            HyJumpMotion.InertiaStep(grounded, 1f, 1f) == Vector3.Zero &&
            HyJumpMotion.InertiaStep(grounded, 11.76f, 0f) == Vector3.Zero,
            "jump inertia restores only the scaled part of the ground step and stays off at native speed");
        Require(new HyMotionSettings(1, 1) is { JumpInertia: 1 } &&
            new HyMotionSettings(11.76f, 8.92f) { JumpInertia = 0.5f }.IsValid &&
            !new HyMotionSettings(11.76f, 8.92f) { JumpInertia = 3f }.IsValid,
            "jump inertia is bounded in the movement settings");
        var uniform = HyMotionSettings.Uniform(11.76f);
        Require(uniform is { GroundSpeed: 11.76f, AirSpeed: 11.76f, JumpInertia: 1f } && uniform.IsValid,
            "one speed slider drives ground speed, air speed and jump inertia together");
        var step = HyGhostMotion.Step(Vector3.UnitZ, MathF.PI, 1f / 60, 3);
        Require(Vector3.DistanceSquared(step, new(0, 0, .05f)) < 1e-8f &&
            HyGhostMotion.Step(Vector3.UnitY, 0, .01f, 3).Y > 0 &&
            HyGhostMotion.Step(-Vector3.UnitY, 0, .01f, 3).Y < 0,
            "ghost moves with the camera and offers signed vertical inputs");
        Console.WriteLine("PASS double-tap window and camera-relative 3D ghost movement.");
        var gazeRole = Guid.NewGuid();
        var worldPoint = new Vector3(4, 6, -2);
        var look = new AaaGaze(ActorGazeChannel.Head, true, Vector3.Zero, 1, gazeRole, false)
            { FallbackPosition = worldPoint };
        var bound = AaaMirrorPayloads.BindGaze([look], _ => 420)[0];
        var fallback = AaaMirrorPayloads.BindGaze([look], _ => null)[0];
        var moving = AaaMirrorPayloads.BindGaze([look with { FallbackPosition = worldPoint + Vector3.UnitX }], _ => null)[0];
        Require(bound is { Enabled: true, NativeMode: 1, NativeTargetId: 420 } &&
            fallback.Enabled && fallback.NativeMode == 3 && fallback.Target == worldPoint &&
            moving.Target == worldPoint + Vector3.UnitX &&
            !AaaMirrorPayloads.BindGaze([look with { Enabled = false }], _ => null)[0].Enabled &&
            !AaaMirrorPayloads.BindGaze([look with { FallbackPosition = null }], _ => null)[0].Enabled,
            "linked gaze prefers local targets, follows verified fallback coordinates and honors release");
        Console.WriteLine("PASS shared gaze switches to verified coordinates when a room role is unavailable.");

        using var game = new Lumina.GameData(sqpack, new()
        {
            CacheFileResources = false,
            DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified
        });
        var mounts = HyMountCatalog.Index(game.Excel.GetSheet<Lumina.Excel.Sheets.Mount>()!);
        Require(mounts.Length > 100 && mounts.All(row => row.Id != 0 && row.ModelId != 0) &&
            mounts.Select(row => row.Id).Distinct().Count() == mounts.Length, "client mount model links");
        foreach (ushort id in new ushort[] { LocomotionData.GndJumpStart, LocomotionData.GndJumpFall,
            LocomotionData.GndJumpLand, LocomotionData.MntIdle, LocomotionData.MntRun,
            LocomotionData.FlyIdle, LocomotionData.FlyRunF, LocomotionData.FlyUp, LocomotionData.FlyDown,
            LocomotionData.FlyTakeoff })
        {
            Require(game.Excel.GetSheet<Lumina.Excel.Sheets.ActionTimeline>()!.TryGetRow(id, out var row) &&
                game.FileExists($"chara/action/{row.Key.ExtractText()}.tmb"), $"real timeline asset {id}");
        }
        Console.WriteLine($"PASS {mounts.Length} named mount/model links and 10 jump/riding timeline assets from local SqPack.");

        VerifyNativeSample();

        var airborne = new ActorMountFrame(mounts[0].Id, 42, .75f);
        var landed = new ActorMountFrame(airborne.Id, 43, 1);
        var ground = new ActorMountFrame(0, 0, 1);
        var timeline = new ActorTimeline
        {
            Keyframes = [new() { Time = 0, Position = start, Mount = airborne },
                new() { Time = 1, Position = middle, Mount = landed },
                new() { Time = 2, Position = end, Mount = ground }]
        };
        var json = new JsonSerializerOptions { IncludeFields = true };
        var track = JsonSerializer.Deserialize<ActorTimeline>(JsonSerializer.Serialize(timeline, json), json)!;
        Require(TimelineMath.Sample(track, .5f).Mount == airborne && TimelineMath.Sample(track, 1f).Mount == landed &&
            TimelineMath.Sample(track, 2f).Mount == ground && TimelineMath.Sample(track, 1f).Position == middle,
            "airborne root height, mount motion and dismount persist in the editable root timeline");

        var profile = AaaMirrorPayloads.Profile(Guid.NewGuid(), "layout", "rig", [],
            new() { Character = new AnamnesisCharaFile { Race = Races.Hyur, ModelType = 17 } });
        var before = AaaMirrorPayloads.Frame(profile, timeline.Keyframes[0],
            [new() { Slot = 0, ActionTimelineId = LocomotionData.FlyIdle, Speed = 1 }],
            new(true, [], null, null, []) { MountId = airborne.Id, Mount = airborne });
        var after = AaaMirrorPayloads.Frame(profile, timeline.Keyframes[1],
            [new() { Slot = 0, ActionTimelineId = LocomotionData.FlyUp, Speed = 1 }],
            new(true, [], null, null, []) { MountId = landed.Id, Mount = landed });
        var initialPacket = ActorPacketPort.Encode(profile, before);
        var nextPacket = ActorPacketPort.Encode(profile, after);
        var delta = ActorPacketPort.Difference(initialPacket, nextPacket);
        Require(delta != null && delta.Fields.Keys.ToHashSet().SetEquals(["root", "animation", "effects"]),
            "only existing channels carry the observed travel and mount animation");
        var shape = JsonSerializer.SerializeToElement(landed);
        Require(shape.EnumerateObject().Select(p => p.Name).ToHashSet().SetEquals(["Id", "Animation", "Speed"]),
            "the wire mount shape has no HY marker");
        var merged = ActorPacketPort.Apply(profile.RoleId, initialPacket, delta!);
        var readBefore = AaaMirrorPayloads.ReadFrame(profile, before, "rig", _ => null);
        var readAfter = AaaMirrorPayloads.ReadFrame(profile, MirrorActorPackets.ReadFrame(merged.Frame, profile), "rig", _ => null);
        Require(readBefore.Mount == airborne && readAfter.Mount == landed &&
            readAfter.Root.Position == middle && readAfter.Animation.Single().ActionTimelineId == LocomotionData.FlyUp &&
            AaaMirrorFrameInterpolation.Sample(readBefore, readAfter, .5f).Mount == airborne &&
            AaaMirrorFrameInterpolation.Sample(readBefore, readAfter, 1).Mount == landed,
            "the existing actor decoder and buffered player read travel, rider clip and child motion");
        Require(JsonSerializer.Deserialize<ActorMountFrame>("""{"Id":0,"Animation":0,"Speed":1,"Flying":true}""") == ground,
            "old QA files containing the optional flight marker still load");
        Console.WriteLine("PASS editable root and normal mount frames, old QA data and actor root/animation/effects round-trip without a HY marker.");
    }

    private static unsafe void VerifyNativeSample()
    {
        NativeCharacter native = default;
        NativeCharacter child = default;
        DrawObject draw = default;
        native.GameObject.Position = new(4, 8, 12);
        native.GameObject.Rotation = .15f;
        native.GameObject.DrawObject = &draw;
        draw.Position = new(4, 8.5f, 12);
        var rotation = Quaternion.CreateFromYawPitchRoll(.4f, .2f, -.1f);
        draw.Rotation = new(rotation.X, rotation.Y, rotation.Z, rotation.W);
        var player = DispatchProxy.Create<IPlayerCharacter, CaptureProxy>();
        ((CaptureProxy)(object)player).Native = (nint)(&native);
        var objects = DispatchProxy.Create<IObjectTable, CaptureProxy>();
        ((CaptureProxy)(object)objects).Player = player;
        var log = DispatchProxy.Create<IPluginLog, RootSourceProbe.NullProxy>();
        var driver = new ActorRootDriver(DispatchProxy.Create<ITargetManager, RootSourceProbe.NullProxy>(), objects, log);
        var binding = ActorResolver.Snapshot(player);
        Require(driver.TryBindActor(binding) && driver.TryReadForRecording(out var rendered, out var logical) &&
            rendered.Position == new Vector3(4, 8.5f, 12) && rendered.ModelRotation is { } actual &&
            MathF.Abs(Quaternion.Dot(rotation, actual)) > .9999f &&
            logical == new ActorRootRecordingReference(new(4, 8, 12), .15f) &&
            driver.CurrentReadSource == ActorRootReadSource.NativeDrawObject, "rendered transform and separate logical reference");
        Require(driver.TryReadActor(binding, out var publisher) && publisher.Position == new Vector3(4, 8.5f, 12),
            "room publisher samples the rendered transform");
        native.GameObject.DrawObject = null;
        Require(driver.TryReadForRecording(out var fallback, out var fallbackRef) && fallback.Position == new Vector3(4, 8, 12) &&
            fallback.ModelRotation == null && fallbackRef == new ActorRootRecordingReference(fallback.Position, .15f) &&
            driver.CurrentReadSource == ActorRootReadSource.NativeGameObject, "logical fallback while draw model reloads");
        native.GameObject.DrawObject = &draw;

        var client = DispatchProxy.Create<IClientState, RootSourceProbe.NullProxy>();
        // These drivers are read-only fixtures. The native allocator and its
        // teardown entry points are not initialized in this process.
        var standard = new BrioActorSpawnDriver(client, objects, log);
        var isolated = new BrioActorSpawnDriver(client, objects, log) { CanSampleDetachedLocalPlayer = () => true };
        Require(standard.ReadMountFrame(binding) == null && isolated.ReadMountFrame(binding) == new ActorMountFrame(0, 0, 1),
            "same native mount reader accepts only verified local capture when logged-out");
        native.Mount.MountObject = &child;
        Require(isolated.ReadMountFrame(binding) == null, "a remaining mount model is not reported as fully dismounted");
        native.Mount.MountId = 9;
        Require(isolated.ReadMountFrame(binding) == null, "an unready child model is not reported as ready");
        native.Mount.MountId = 0;
        native.Mount.MountObject = null;
        binding.EntityId++;
        Require(isolated.ReadMountFrame(binding) == null, "a different actor cannot use the capture exception");
        Console.WriteLine("PASS SDK fixture separates logical/render transforms and checks exact local mount identity and readiness.");
    }

    public class CaptureProxy : DispatchProxy
    {
        internal nint Native;
        internal IPlayerCharacter? Player;

        protected override unsafe object? Invoke(MethodInfo? method, object?[]? args)
        {
            var address = (NativeCharacter*)Native;
            return method?.Name switch
            {
                "get_LocalPlayer" or "get_Item" => Player,
                "get_Length" => 1,
                "GetEnumerator" => ((IEnumerable<IGameObject>)[Player!]).GetEnumerator(),
                "get_Address" => Native,
                "get_GameObjectId" => 1001UL,
                "get_EntityId" => 1001U,
                "get_BaseId" => 0U,
                "get_ObjectIndex" => (ushort)0,
                "get_ObjectKind" => (ObjectKind)FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc,
                "get_Name" => new SeString(),
                "get_Position" => (Vector3)address->GameObject.Position,
                "get_Rotation" => address->GameObject.Rotation,
                _ => throw new NotSupportedException(method?.Name)
            };
        }
    }

    private static void Require(bool value, string label)
    {
        if (!value) throw new InvalidOperationException($"HY action check failed: {label}");
    }
}
