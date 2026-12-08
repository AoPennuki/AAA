#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TimelineRecorder.Mirror.Aaa;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace TimelineRecorder.Game;

// Observe the renderer's world-root children. The game retains ownership of every pointer.
internal sealed unsafe class NativeDutySchedulerVfx
{
    private const int MaxChildren = 8192;
    private sealed record Job(ulong Native, AaaDutyVfx FirstPose, long FirstSeen);
    private readonly Dictionary<nint, Job> jobs = [];
    private readonly Queue<(Job Job, long Ended)> ended = new();
    private (nint Layout, nint World, Guid Visit, uint Filter, uint? Stage) scope;
    private AaaDutyVfx[]? previous;
    private long nextRead;
    private uint nextId;

    internal AaaDutyVfx[]? Read(nint layoutAddress, Guid visit, IReadOnlySet<nint>? layoutGraphics,
        Func<IReadOnlySet<nint>> ownedGraphics, int capacity, uint? stage = null, bool observeBetweenFrames = false)
    {
        var layout = NativeDutyEffects.ReadActiveLayout(layoutAddress);
        if (layout == null || layoutGraphics == null || World.Addresses.Instance.Value == 0)
        {
            Reset();
            return null;
        }
        var world = World.Instance();
        if (world == null)
        {
            Reset();
            return null;
        }
        long now = Environment.TickCount64;
        var current = (layoutAddress, (nint)world, visit, layout->LayerFilterKey, stage);
        if (scope != current)
        {
            Reset();
            scope = current;
        }
        if (now < nextRead) return previous;
        nextRead = now + (observeBetweenFrames ? 16 : 50);
        previous = ReadChildren(&world->Object, layoutGraphics, ownedGraphics(), capacity, now);
        if (previous == null) Reset();
        return previous;
    }

    internal void Reset()
    {
        scope = default;
        jobs.Clear();
        ended.Clear();
        previous = null;
        nextRead = 0;
    }

    internal AaaDutyVfx[]? ReadChildren(SceneObject* root, IReadOnlySet<nint> layoutGraphics,
        IReadOnlySet<nint> ownedGraphics, int capacity, long now)
    {
        if (root == null) return null;
        var samples = new List<AaaDutyVfx>();
        var live = new HashSet<nint>();
        var first = root->ChildObject;
        int budget = MaxChildren;
        for (var node = first; node != null;)
        {
            if (--budget < 0 || node == root || node->ParentObject != root) return null;
            nint address = (nint)node;
            if (!layoutGraphics.Contains(address) && !ownedGraphics.Contains(address) &&
                node->VirtualTable != null && node->VirtualTable->GetObjectType != null &&
                node->GetObjectType() == ObjectType.VfxObject &&
                NativeDutyWorldVfx.ReadGraphics((VfxObject*)node, 1, out ulong job) is { } sample &&
                !IsGroundCursor(sample.Asset))
            {
                live.Add(address);
                if (!jobs.TryGetValue(address, out var existing) || existing.Native != job ||
                    existing.FirstPose.Asset != sample.Asset)
                {
                    if (existing != null) RecordEnd(existing, now);
                    uint id = ++nextId;
                    jobs[address] = existing = new(job, sample with { Instance = id, Generation = id }, now);
                }
                samples.Add(sample with
                {
                    Instance = existing.FirstPose.Instance, Generation = existing.FirstPose.Generation,
                    AgeMs = (int)Math.Clamp(now - existing.FirstSeen, 0, AaaDutyVfx.MaxAgeMs)
                });
            }
            node = node->NextSiblingObject;
            if (node == first) break;
        }
        foreach (nint address in jobs.Keys.Where(address => !live.Contains(address)).ToArray())
        {
            if (jobs.Remove(address, out var previousJob) && !layoutGraphics.Contains(address) && !ownedGraphics.Contains(address))
                RecordEnd(previousJob, now);
        }
        return samples.OrderByDescending(sample => sample.Generation).Take(capacity)
            .OrderBy(sample => sample.Instance).ToArray();
    }

    internal AaaDutyVfxPulse[] ReadPulses(long now)
    {
        while (ended.TryPeek(out var effect) && now - effect.Ended > AaaDutyVfxPulse.RetainMs) ended.Dequeue();
        return ended.Select(effect => new AaaDutyVfxPulse(
            effect.Job.FirstPose with { AgeMs = (int)(now - effect.Job.FirstSeen) },
            (int)(effect.Ended - effect.Job.FirstSeen))).ToArray();
    }

    private void RecordEnd(Job job, long now)
    {
        if (now - job.FirstSeen is <= 0 or > AaaDutyVfxPulse.MaxDurationMs) return;
        if (ended.Count >= AaaDutyVfxPulse.Capacity) ended.Dequeue();
        ended.Enqueue((job, now));
    }

    // NativeGroundReticle evidence lists the two normal aiming layers and the special-action cursor.
    private static bool IsGroundCursor(string path) =>
        path.Equals("vfx/common/eff/gl_target1.avfx", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("vfx/common/eff/gl_target2.avfx", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("vfx/common/eff/gt_sommon0f.avfx", StringComparison.OrdinalIgnoreCase);
}
