#nullable enable
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    private sealed class WorldChannel(string id, bool time)
    {
        internal readonly string Id = id;
        internal readonly string Key = AaaSharedScene.Key(id);
        internal readonly bool Time = time;
        internal (int Value, int Day) Local = (-1, 0);
        internal (int Value, int Day)? Pending;
        internal (int Value, int Day) Sent;
        internal long RetryAt;
        internal long ConfirmedWriteRevision;
        internal Task<MirrorWriteResult>? Write;
    }

    private readonly record struct WorldEdit(int Value, int Day);
    private const string WorldRecordPrefix = "aaa-room-world-";
    private WorldChannel[] worldChannels = [];
    private string? roomWorldLayout;
    private long nextRoomWorld;
    private bool roomWorldFollowingHost;

    private void AdvanceRoomWorld(AaaMirrorRoomSession session, string? layout, long now,
        bool followHost = false, byte? nativeDutyWeather = null)
    {
        if (layout == null) { ClearRoomWorld(apply: false); return; }
        if (roomWorldLayout != layout)
        {
            ClearRoomWorld(apply: false);
            roomWorldLayout = layout;
            string map = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(layout)))[..16];
            string prefix = WorldRecordPrefix + map + "-" + session.Member.Id.ToString("N");
            worldChannels = [new(prefix + "-w", time: false), new(prefix + "-t", time: true)];
        }
        var replica = session.Receiver.View;
        if (!replica.Revision.HasValue || now < nextRoomWorld && followHost == roomWorldFollowingHost) return;
        nextRoomWorld = now + 125;
        var local = editor.ReadLocalRoomWorld();
        var localWeather = (local.Weather is { } id ? (int)id : -1, 0);
        var localTime = local.Time is { } stamp ? (stamp.Second, stamp.Day) : (-1, 0);
        roomWorldFollowingHost = followHost;
        var weather = Advance(worldChannels[0], localWeather);
        var time = Advance(worldChannels[1], localTime);
        editor.ApplyRoomWorld(weather is { Value: >= 0 } w ? (byte)w.Value :
            local.Weather.HasValue && !followHost ? null : nativeDutyWeather,
            time is { Value: >= 0 } t ? (t.Value, t.Day) : null);

        WorldEdit? Advance(WorldChannel channel, (int Value, int Day) changed)
        {
            if (channel.Write is { IsCompleted: true } finished)
            {
                channel.Write = null;
                if (finished.IsCompletedSuccessfully && finished.Result.Accepted)
                {
                    channel.ConfirmedWriteRevision = finished.Result.ProjectRevision ?? finished.Result.Revision;
                    if (channel.Pending == channel.Sent) channel.Pending = null;
                }
                else
                {
                    Observe(finished);
                    channel.RetryAt = now + 700;
                }
            }
            if (changed != channel.Local)
            {
                channel.Local = changed;
                if (!followHost) channel.Pending = changed;
            }
            if (followHost) channel.Pending = null;

            string suffix = channel.Time ? "-t" : "-w";
            bool anyRemote = false;
            long revision = 0;
            WorldEdit? confirmed = null;
            foreach (var (key, payload) in replica.Project)
            {
                if (!key.StartsWith("object:" + WorldRecordPrefix, StringComparison.Ordinal) ||
                    !key.EndsWith(suffix, StringComparison.Ordinal)) continue;
                if (followHost && !key.EndsWith("-" + Guid.Empty.ToString("N") + suffix, StringComparison.Ordinal)) continue;
                long candidate = replica.ProjectRevisions.GetValueOrDefault(key);
                if (candidate <= revision ||
                    !TryReadWorldRecord(payload, layout, channel.Time, out var edit)) continue;
                confirmed = edit;
                revision = candidate;
                anyRemote = key != channel.Key;
            }

            if (!followHost && channel.Write == null && channel.Pending is { } pending && now >= channel.RetryAt)
            {
                channel.Sent = pending;
                var placeholder = new SceneObjectEntry
                {
                    Id = channel.Id, Name = channel.Time ? "房间时间" : "房间天气",
                    Kind = SceneObjectKind.PointLight, Enabled = false
                };
                var metadata = AaaSharedScene.Encode(placeholder, layout);
                var body = System.Text.Json.Nodes.JsonNode.Parse(metadata.GetRawText())!.AsObject();
                body["RoomWorld"] = JsonSerializer.SerializeToNode(new WorldEdit(pending.Value, pending.Day));
                channel.Write = session.SendLiveObjectAsync(channel.Id, replica.ProjectRevisions.GetValueOrDefault(channel.Key),
                    JsonSerializer.SerializeToElement(body), stop!.Token);
            }
            // Local edits are previewed by the normal world controls while the relay confirms them.
            return followHost ? confirmed : anyRemote && revision >= channel.ConfirmedWriteRevision &&
                channel.Pending == null && channel.Write == null ? confirmed : null;
        }
    }

    private static bool TryReadWorldRecord(JsonElement value, string layout, bool time, out WorldEdit edit)
    {
        edit = default;
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("LayoutId", out var scope) ||
            scope.ValueKind != JsonValueKind.String || scope.GetString() != layout ||
            !value.TryGetProperty("RoomWorld", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty(nameof(WorldEdit.Value), out var number) || number.ValueKind != JsonValueKind.Number ||
            !number.TryGetInt32(out int amount) ||
            !data.TryGetProperty(nameof(WorldEdit.Day), out var date) || date.ValueKind != JsonValueKind.Number ||
            !date.TryGetInt32(out int day)) return false;
        if (amount != -1 && (time ? amount is < 0 or >= 86400 || day is < 1 or > 32 : amount is < 1 or > 255))
            return false;
        edit = new(amount, day);
        return true;
    }

    private void ClearRoomWorld(bool apply)
    {
        if (roomWorldLayout == null) return;
        foreach (var channel in worldChannels)
            if (channel.Write != null) Observe(channel.Write);
        worldChannels = [];
        roomWorldLayout = null;
        nextRoomWorld = 0;
        roomWorldFollowingHost = false;
        editor.ApplyRoomWorld(null, null, apply);
    }
}
