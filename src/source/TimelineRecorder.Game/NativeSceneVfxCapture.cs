#nullable enable
using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed record NativeSceneVfxFrame(nint Layout, AaaDutyVfx[]? Placed,
    AaaDutyVfx[]? Scheduled, AaaDutyVfxPulse[] Pulses)
{
    internal NativeSceneModelFrame? Models { get; init; }
}

internal sealed unsafe class NativeSceneVfxCapture(Func<IReadOnlySet<nint>> ownedGraphics, Func<IReadOnlySet<nint>>? ownedGroups = null)
{
    private readonly NativeDutyWorldVfx placed = new();
    private readonly NativeDutySchedulerVfx scheduled = new();
    private readonly NativeSceneModels models = new(ownedGroups);

    internal NativeSceneVfxFrame? Read(Guid take, int placedCapacity = NativeDutyWorldVfx.LocalCapacity,
        int scheduledCapacity = NativeDutyWorldVfx.LocalCapacity, bool includeModels = false)
    {
        if (LayoutWorld.Addresses.Instance.Value == 0) return null;
        var world = LayoutWorld.Instance();
        if (world == null) return null;
        nint address = (nint)world->ActiveLayout;
        if (NativeDutyEffects.ReadActiveLayout(address) == null) return null;
        var layout = placed.Read(address, take, placedCapacity);
        var live = scheduled.Read(address, take, placed.LayoutGraphics, ownedGraphics, scheduledCapacity,
            observeBetweenFrames: true);
        return new(address, layout, live, live == null ? [] : scheduled.ReadPulses(Environment.TickCount64))
            { Models = includeModels ? models.Read(take) : null };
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
