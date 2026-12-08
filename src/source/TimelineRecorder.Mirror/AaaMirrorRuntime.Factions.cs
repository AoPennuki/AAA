#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    internal sealed record FactionView(IReadOnlyDictionary<Guid, RoomFaction> Assignments, bool Writing, string? Status);

    private IReadOnlyDictionary<Guid, RoomFaction> factions = RoomFactions.Default;
    private long factionRevision;
    private long waitForFactionRevision;
    private readonly Dictionary<Guid, RoomFaction> pendingFactions = [];
    private Task<MirrorWriteResult>? factionWrite;
    private string? factionStatus;

    internal void SetRoomFaction(Guid member, RoomFaction faction) => commands.Enqueue(() =>
    {
        if (room?.Host == null || !roster.RoomFactions || faction > RoomFaction.Team4 ||
            !roster.Members.Any(candidate => candidate.Id == member)) return;
        pendingFactions[member] = faction;
        factionStatus = null;
    });

    private void AdvanceRoomFactions(AaaMirrorRoomSession session, bool sceneReady)
    {
        if (!roster.RoomFactions)
        {
            editor.LocalRoomEntities?.SetHostileRoomActors([]);
            return;
        }

        var replica = session.Receiver.View;
        long revision = replica.ProjectRevisions.GetValueOrDefault(RoomFactions.Key);
        if (factionRevision != revision)
        {
            factions = replica.Project.TryGetValue(RoomFactions.Key, out var data) &&
                RoomFactions.TryRead(data, out var accepted) ? accepted : RoomFactions.Default;
            factionRevision = revision;
        }
        if (editor.LocalRoomEntities is { } carrier)
            carrier.SetHostileRoomActors(!sceneReady || !showOthers ? [] : session.Receiver.ReadRoomFactionActors()
                .Where(actor => RoomFactions.Between(factions, session.Member.Id, actor.Owner) == RoomRelation.Hostile)
                .Select(actor => actor.Generation));

        if (factionWrite is { IsCompleted: true } completed)
        {
            factionWrite = null;
            if (completed.IsCompletedSuccessfully && completed.Result is { Accepted: true, ProjectRevision: { } saved })
                waitForFactionRevision = saved;
            else
                factionStatus = completed.IsCompletedSuccessfully && completed.Result.Reason == "Project entry changed"
                    ? "阵营已更新，请按最新状态重新选择。"
                    : "未能更新阵营，请重试。";
        }
        if (session.Host == null || factionWrite != null || revision < waitForFactionRevision || pendingFactions.Count == 0)
            return;

        var members = roster.Members.Select(member => member.Id).ToHashSet();
        var updated = factions.Where(assignment => members.Contains(assignment.Key)).ToDictionary();
        bool changed = false;
        foreach (var (member, team) in pendingFactions)
        {
            if (!members.Contains(member) || RoomFactions.Of(updated, member) == team) continue;
            if (team == RoomFaction.Team1) updated.Remove(member);
            else updated[member] = team;
            changed = true;
        }
        pendingFactions.Clear();
        if (!changed) return;
        factionWrite = session.SendRoomFactionsAsync(updated, revision, stop!.Token);
        Observe(factionWrite);
    }

    private void ClearRoomFactions()
    {
        editor.LocalRoomEntities?.SetHostileRoomActors([]);
        factions = RoomFactions.Default;
        factionRevision = waitForFactionRevision = 0;
        pendingFactions.Clear();
        factionWrite = null;
        factionStatus = null;
    }
}
