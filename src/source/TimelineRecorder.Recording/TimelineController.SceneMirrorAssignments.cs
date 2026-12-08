using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private HashSet<int> MatchSavedMirrorActorSlots(IEnumerable<SceneActorSlot> imported,
        Dictionary<int, TimelineActorEntity> slots)
    {
        var savedMirrors = imported.Where(slot => slot.MirrorAssignment.HasValue).ToArray();
        if (savedMirrors.Length == 0) return [];

        var owned = slots.Values.Where(actor => actor.MirrorAssignment.HasValue && actorSpawnDriver?.Owns(actor.Binding) == true)
            .ToLookup(actor => (actor.MirrorAssignment!.Value.RoomId, actor.MirrorAssignment!.Value.OwnerId, actor.MirrorAssignment!.Value.RoleId));
        var displaced = new List<TimelineActorEntity>();
        foreach (var slot in savedMirrors)
            if (slots.Remove(slot.ActorSlot, out var actor)) displaced.Add(actor);

        var ambiguous = new HashSet<int>();
        foreach (var slot in savedMirrors)
        {
            var assignment = slot.MirrorAssignment!.Value;
            var matches = owned[(assignment.RoomId, assignment.OwnerId, assignment.RoleId)].Take(2).ToArray();
            if (matches.Length > 1)
            {
                ambiguous.Add(slot.ActorSlot);
                continue;
            }
            if (matches.Length == 0) continue;
            var actor = matches[0];
            int previousSlot = slots.FirstOrDefault(entry => entry.Value == actor).Key;
            if (previousSlot != 0) slots.Remove(previousSlot);
            slots.Add(slot.ActorSlot, actor);
        }

        // A moved mirror can leave the archived slot for an ordinary actor vacant.
        var used = slots.Values.ToHashSet();
        foreach (var slot in imported.Where(slot => !slot.MirrorAssignment.HasValue && !slots.ContainsKey(slot.ActorSlot)))
        {
            var matches = displaced.Where(actor => !used.Contains(actor) && SameSceneBinding(actor.Binding, slot.SavedBindingMetadata))
                .Take(2).ToArray();
            if (matches.Length != 1) continue;
            slots.Add(slot.ActorSlot, matches[0]);
            used.Add(matches[0]);
        }
        return ambiguous;
    }

    private void RestoreSavedMirrorAssignment(TimelineActorEntity actor, MirrorRoleAssignment? assignment)
    {
        actor.MirrorAssignment = assignment;
        if (assignment is not { } saved) return;
        foreach (var older in ActorWorkspaceEntries)
            if (older != actor && older.MirrorAssignment?.Matches(saved.RoomId, saved.OwnerId, saved.RoleId) == true)
                older.MirrorAssignment = null;
    }
}
