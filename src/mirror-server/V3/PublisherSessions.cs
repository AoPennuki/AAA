using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace TimelineRecorder.Mirror.V3;

internal sealed class PublisherSessions(TimeSpan grace, CancellationToken stopping)
{
    private const int MaxRooms = 32;
    private readonly object gate = new();
    private readonly Dictionary<string, Room> rooms = new(StringComparer.Ordinal);
    internal TimeSpan Grace => grace;

    internal sealed class Room(string code, string? resumeToken, bool requirePairing)
    {
        internal string Code { get; } = code;
        internal string? ResumeToken { get; } = resumeToken;
        internal TransportSession Transport { get; } = new(requirePairing ? new RoomPairing(resumeToken!) : null);
        internal bool Attached { get; set; } = true;
        internal long DetachedAt { get; set; }
        internal bool ExpiryScheduled { get; set; }
    }

    internal Room? Open(OpenSession hello)
    {
        lock (gate)
        {
            if (hello.ResumeToken is { } supplied)
            {
                var room = FindRoom(hello.Code);
                if (room is null || room.Attached || room.ResumeToken is null ||
                    supplied.Length != room.ResumeToken.Length || !CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(room.ResumeToken)))
                    return null;
                room.Attached = true;
                room.Transport.HostOnline = true;
                return room;
            }

            if (rooms.Count >= MaxRooms) return null;
            string code;
            do { code = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)); }
            while (rooms.ContainsKey(code));
            var created = new Room(code, hello.AllowResume ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) : null,
                hello.RequirePairing);
            rooms.Add(code, created);
            return created;
        }
    }

    internal PairingReply JoinShortCode(PairingCommand command)
    {
        if (!NetworkRoomCode.TryNormalize(command.RoomCode, out var code)) return RoomPairing.Denied;
        lock (gate)
        {
            foreach (var room in rooms.Values)
                if ((room.Attached || Stopwatch.GetElapsedTime(room.DetachedAt) < grace) &&
                    room.Transport.AdmitShortCode(command with { RoomCode = code }))
                    return new(true, Joined: true, RoomCode: room.Code);
            return RoomPairing.Denied;
        }
    }

    internal TransportSession? Find(string? code)
    {
        lock (gate) return FindRoom(code)?.Transport;
    }

    private Room? FindRoom(string? code)
    {
        if (!TransportSocket.IsPairCode(code) || !rooms.TryGetValue(code!.ToUpperInvariant(), out var room))
            return null;
        if (room.Attached || Stopwatch.GetElapsedTime(room.DetachedAt) < grace) return room;
        End(room);
        return null;
    }

    internal void Detach(Room room, bool intentional)
    {
        lock (gate)
        {
            if (intentional || room.ResumeToken is null || stopping.IsCancellationRequested)
            {
                End(room);
                return;
            }

            room.Attached = false;
            room.Transport.HostOnline = false;
            room.DetachedAt = Stopwatch.GetTimestamp();
            if (!room.ExpiryScheduled)
            {
                room.ExpiryScheduled = true;
                _ = ExpireAsync(room);
            }
        }
    }

    private async Task ExpireAsync(Room room)
    {
        while (true)
        {
            TimeSpan remaining;
            lock (gate)
            {
                remaining = grace - Stopwatch.GetElapsedTime(room.DetachedAt);
                if (room.Attached || remaining <= TimeSpan.Zero || stopping.IsCancellationRequested)
                {
                    room.ExpiryScheduled = false;
                    if (!room.Attached) End(room);
                    return;
                }
            }
            try { await Task.Delay(remaining, stopping); }
            catch (OperationCanceledException) { }
        }
    }

    private void End(Room room)
    {
        if (rooms.TryGetValue(room.Code, out var existing) && ReferenceEquals(existing, room))
            rooms.Remove(room.Code);
        room.Transport.End();
    }
}
