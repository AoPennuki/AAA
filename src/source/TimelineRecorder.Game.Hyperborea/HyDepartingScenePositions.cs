#nullable enable
using System;
using System.Collections.Generic;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace TimelineRecorder.Game.Hyperborea;

internal sealed unsafe class HyDepartingScenePositions(IGameInteropProvider interop) : IDisposable
{
    private delegate nint GetPosition(GameObject* actor);
    private readonly record struct Link(ushort Slot, uint Entity, uint Layout, uint BaseId, nint Group)
    {
        internal static Link Read(GameObject* actor) => new(actor->ObjectIndex, actor->EntityId, actor->LayoutId,
            actor->BaseId, (nint)actor->SharedGroupLayoutInstance);
    }

    private Hook<GetPosition>? position;
    private volatile Dictionary<nint, Link> departing = [];

    internal void Prepare(IObjectTable objects)
    {
        var snapshot = new Dictionary<nint, Link>(departing);
        foreach (var actor in objects)
        {
            if (actor.Address == 0) continue;
            var native = (GameObject*)actor.Address;
            // Retain the identity of the outgoing attachment, never dereference it after loading begins.
            if (native->SharedGroupLayoutInstance != null)
                snapshot[actor.Address] = Link.Read(native);
        }
        if (snapshot.Count == 0) return;

        if (position == null)
        {
            var address = GameObject.Addresses.GetPosition.Value;
            if (address == 0 || !HasSharedGroupPositionBranch(address))
                throw new InvalidOperationException("当前客户端未核对到布景位置读回入口。");
            position = interop.HookFromAddress<GetPosition>(address, ReadPosition);
        }
        departing = snapshot;
        if (!position.IsEnabled) position.Enable();
    }

    // The two QA executable builds both resolve this SDK entry. These bytes cover
    // the SharedGroup pointer load and virtual position dispatch from the crash stack.
    private static bool HasSharedGroupPositionBranch(nint address)
    {
        ReadOnlySpan<byte> expected = [0x48, 0x8B, 0x91, 0x08, 0x01, 0, 0, 0x48, 0x85, 0xD2, 0x74, 0x0D,
            0x48, 0x8B, 0x02, 0x48, 0x8B, 0xCA, 0x48, 0xFF, 0xA0, 0, 0x02, 0, 0];
        return new ReadOnlySpan<byte>((void*)(address + 0x12), expected.Length).SequenceEqual(expected);
    }

    private nint ReadPosition(GameObject* actor)
    {
        if (actor != null && departing.TryGetValue((nint)actor, out var saved) && saved == Link.Read(actor))
            return (nint)(&actor->Position);
        return position!.Original(actor);
    }

    internal void Prune(IObjectTable objects)
    {
        var current = departing;
        Dictionary<nint, Link>? remaining = null;
        foreach (var (address, link) in current)
        {
            if (link.Slot < objects.Length && objects[link.Slot] is { } actor && actor.Address == address &&
                Link.Read((GameObject*)address) == link) continue;
            remaining ??= new(current);
            remaining.Remove(address);
        }
        if (remaining == null) return;
        departing = remaining;
        if (remaining.Count == 0 && position?.IsEnabled == true) position.Disable();
    }

    internal void Reset()
    {
        departing = [];
        if (position?.IsEnabled == true) position.Disable();
    }

    public void Dispose()
    {
        Reset();
        position?.Dispose();
        position = null;
    }
}
