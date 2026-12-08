#nullable enable
using System;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;

namespace TimelineRecorder.Game;

// Adapted from CGF NativeTargetRecovery.cs (1355bb75). This is target lifecycle
// handling, shared by native mouse, keyboard and controller selection.
internal sealed class LocalRoomTargetRecovery(ITargetManager targets, Func<ushort, IGameObject?> atIndex)
{
    private readonly record struct Identity(ushort Slot, nint Address, ulong Object, uint Entity, uint Data, ObjectKind Kind);
    private Identity? hard, soft, focus, previous;

    private static Identity? Read(IGameObject? obj) => obj is { Address: not 0 }
        ? new(obj.ObjectIndex, obj.Address, obj.GameObjectId, obj.EntityId, obj.BaseId, obj.ObjectKind) : null;

    private IGameObject? Restore(Identity? saved)
    {
        if (saved is not { } identity) return null;
        var live = atIndex(identity.Slot);
        return Read(live) == identity ? live : null;
    }

    internal void Observe(Func<IGameObject, bool> owned)
    {
        Remember(ref hard, targets.Target);
        Remember(ref soft, targets.SoftTarget);
        Remember(ref focus, targets.FocusTarget);
        Remember(ref previous, targets.PreviousTarget);

        void Remember(ref Identity? saved, IGameObject? current)
        {
            if (current == null || !owned(current)) saved = Read(current);
        }
    }

    internal void BeforeDelete(Func<IGameObject, bool> retiring)
    {
        bool Leaving(IGameObject? obj) => obj != null && retiring(obj);
        IGameObject? Surviving(Identity? saved)
        {
            var live = Restore(saved);
            return Leaving(live) ? null : live;
        }

        var oldSoft = targets.SoftTarget;
        var oldPrevious = targets.PreviousTarget;
        bool changeHard = Leaving(targets.Target);
        bool changeSoft = Leaving(oldSoft);
        bool changePrevious = Leaving(oldPrevious);
        var keepSoft = changeSoft ? soft : Read(oldSoft);
        var keepPrevious = changePrevious ? previous : Read(oldPrevious);
        if (changeHard) targets.Target = Surviving(hard);
        // Native hard/soft target setters can change companion target slots.
        if (changeSoft || changeHard && Read(targets.SoftTarget) != keepSoft)
            targets.SoftTarget = Surviving(keepSoft);
        if (Leaving(targets.FocusTarget)) targets.FocusTarget = Surviving(focus);
        if (changePrevious || (changeHard || changeSoft) && Read(targets.PreviousTarget) != keepPrevious)
            targets.PreviousTarget = Surviving(keepPrevious);
        if (Leaving(targets.MouseOverTarget)) targets.MouseOverTarget = null;
        if (Leaving(targets.MouseOverNameplateTarget)) targets.MouseOverNameplateTarget = null;
        if (Leaving(targets.GPoseTarget)) targets.GPoseTarget = null;
    }

    internal void Reset() => hard = soft = focus = previous = null;
}
