#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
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

    private readonly HashSet<Guid> markedHostilePeers = [];
    private volatile IReadOnlySet<Guid> incomingPeerMarks = new HashSet<Guid>();
    private volatile IReadOnlySet<Guid> outgoingPeerMarks = new HashSet<Guid>();

    internal static bool TryNormalizeRoomAlias(string? input, out string alias)
    {
        alias = input?.Trim() ?? "";
        return Encoding.UTF8.GetByteCount(alias) <= 63 && !alias.Any(char.IsControl);
    }

    internal void SetOwnRoomAlias(string? input) => commands.Enqueue(() =>
    {
        if (TryNormalizeRoomAlias(input, out string alias))
            editor.RoomPlayerDisplayAlias = alias.Length == 0 ? null : alias;
    });

    private static bool IsPublishedPlayer(JsonElement profile) =>
        profile.TryGetProperty("localPlayer", out var value) && value.ValueKind == JsonValueKind.True;

    internal bool IsPeerPlayer(Guid role, Guid owner) =>
        room is { } session && owner != session.Member.Id &&
        session.Receiver.View.Actors.TryGetValue(role, out var actor) &&
        actor.Profile.OwnerId == owner && IsPublishedPlayer(actor.Profile.Data);

    internal bool IsPeerMarkedHostile(Guid member) => outgoingPeerMarks.Contains(member);
    internal bool IsPeerHostile(Guid member) => IsPeerMarkedHostile(member) || incomingPeerMarks.Contains(member);

    internal void TogglePeerHostility(Guid member) => commands.Enqueue(() =>
    {
        if (room is not { } session || member == session.Member.Id ||
            !roster.Members.Any(candidate => candidate.Id == member && candidate.Online)) return;
        if (!markedHostilePeers.Remove(member) && markedHostilePeers.Count < MirrorActorPackets.MaxHostilePeers)
            markedHostilePeers.Add(member);
        outgoingPeerMarks = new HashSet<Guid>(markedHostilePeers);
        editor.RoomPlayerHostilePeers = markedHostilePeers.Count == 0 ? null : markedHostilePeers.OrderBy(id => id).ToArray();
    });

    private void AdvancePeerHostility(AaaMirrorRoomSession session, bool sceneReady)
    {
        // The relay authenticates the owner of each published player profile.
        Guid self = session.Member.Id;
        HashSet<Guid>? markedBy = null;
        foreach (var actor in session.Receiver.View.Actors.Values)
        {
            var profile = actor.Profile;
            if (profile.OwnerId is not { } owner || owner == self || !IsPublishedPlayer(profile.Data) ||
                !profile.Data.TryGetProperty("hostilePeers", out var peers) || peers.ValueKind != JsonValueKind.Array ||
                peers.GetArrayLength() > MirrorActorPackets.MaxHostilePeers) continue;
            foreach (var peer in peers.EnumerateArray())
                if (peer.ValueKind == JsonValueKind.String && peer.TryGetGuid(out var id) && id == self)
                {
                    (markedBy ??= []).Add(owner);
                    break;
                }
        }
        if (markedBy == null ? incomingPeerMarks.Count > 0 : !incomingPeerMarks.SetEquals(markedBy))
            incomingPeerMarks = markedBy ?? [];
        if (editor.LocalRoomEntities is { } carrier)
            carrier.SetRoomPeerRedNames(!sceneReady || !showOthers ? [] : session.Receiver.ReadRoomFactionActors(playersOnly: true)
                .Where(actor => IsPeerHostile(actor.Owner)).Select(actor => actor.Generation));
    }

    internal void SetRoomFaction(Guid member, RoomFaction faction) => commands.Enqueue(() =>
    {
        if (room?.Host == null || !roster.RoomFactions || faction > RoomFaction.Team4 ||
            !roster.Members.Any(candidate => candidate.Id == member)) return;
        pendingFactions[member] = faction;
        factionStatus = null;
    });

    private void AdvanceRoomFactions(AaaMirrorRoomSession session, bool sceneReady)
    {
        AdvancePeerHostility(session, sceneReady);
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
        editor.LocalRoomEntities?.SetRoomPeerRedNames([]);
        markedHostilePeers.Clear();
        incomingPeerMarks = new HashSet<Guid>();
        outgoingPeerMarks = new HashSet<Guid>();
        editor.RoomPlayerHostilePeers = null;
        factions = RoomFactions.Default;
        factionRevision = waitForFactionRevision = 0;
        pendingFactions.Clear();
        factionWrite = null;
        factionStatus = null;
    }
}
