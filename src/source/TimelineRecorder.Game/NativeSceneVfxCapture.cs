#nullable enable
using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed record NativeSceneVfxFrame(nint Layout, AaaDutyVfx[]? Placed,
    AaaDutyVfx[]? Scheduled, AaaDutyVfxPulse[] Pulses);

internal sealed unsafe class NativeSceneVfxCapture(Func<IReadOnlySet<nint>> ownedGraphics)
{
    private readonly NativeDutyWorldVfx placed = new();
    private readonly NativeDutySchedulerVfx scheduled = new();

    internal NativeSceneVfxFrame? Read(Guid take)
    {
        if (LayoutWorld.Addresses.Instance.Value == 0) return null;
        var world = LayoutWorld.Instance();
        if (world == null) return null;
        nint address = (nint)world->ActiveLayout;
        if (NativeDutyEffects.ReadActiveLayout(address) == null) return null;
        int capacity = NativeDutyWorldVfx.LocalCapacity;
        var layout = placed.Read(address, take, capacity);
        var live = scheduled.Read(address, take, placed.LayoutGraphics, ownedGraphics, capacity,
            observeBetweenFrames: true);
        return new(address, layout, live, live == null ? [] : scheduled.ReadPulses(Environment.TickCount64));
    }

    internal static SceneObjectFrame ToFrame(AaaDutyVfx sample) => new()
    {
        Value = new()
        {
            Position = sample.Position, Rotation = sample.Rotation, Scale = sample.Scale, Color = sample.Tint
        },
        Speed = sample.Speed
    };
}
