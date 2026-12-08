#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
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
    private sealed class WorldChannel<T>(string prefix, string suffix, string name, T initial) where T : class
    {
        internal readonly string Id = prefix + suffix;
        internal readonly string Key = AaaSharedScene.Key(prefix + suffix);
        internal readonly string Suffix = suffix;
        internal readonly string Name = name;
        internal T Local = initial;
        internal T? Pending;
        internal T? Sent;
        internal long RetryAt;
        internal long ConfirmedWriteRevision;
        internal Task<MirrorWriteResult>? Write;
    }

    private sealed record WorldEdit(int Value, int Day);
    private sealed record EnvironmentEdit(WorldEnvironment? Visuals);
    private const string WorldRecordPrefix = "aaa-room-world-";
    private static readonly JsonSerializerOptions WorldJson = new() { IncludeFields = true };
    private static readonly (string Key, Func<WorldEnvironment, WorldEnvironment> Pick)[] EnvironmentFields =
    [
        ("sky", value => new(SkyTextureId: value.SkyTextureId)),
        ("clouds", value => new() { Clouds = value.Clouds }),
        ("light", value => new(Lighting: value.Lighting)),
        ("fog", value => new() { Fog = value.Fog }),
        ("rain", value => new() { Rain = value.Rain }),
        ("stars", value => new() { Stars = value.Stars }),
        ("dust", value => new() { Particles = value.Particles }),
        ("wind", value => new() { Wind = value.Wind }),
        ("water", value => new() { Water = value.Water }),
        ("indoor", value => new() { IndoorBrightness = value.IndoorBrightness }),
    ];
    private WorldChannel<WorldEdit>? roomWeatherChannel;
    private WorldChannel<WorldEdit>? roomTimeChannel;
    private WorldChannel<EnvironmentEdit>[] roomEnvironmentChannels = [];
    private string? roomWorldLayout;
    private string? roomWorldPrefix;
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
            roomWorldPrefix = AaaSharedScene.Key(WorldRecordPrefix + map + "-");
            roomWeatherChannel = new(prefix, "-w", "房间天气", new(-1, 0));
            roomTimeChannel = new(prefix, "-t", "房间时间", new(-1, 0));
            roomEnvironmentChannels = Array.ConvertAll(EnvironmentFields,
                field => new WorldChannel<EnvironmentEdit>(prefix, "-e-" + field.Key, "房间环境", new(null)));
        }
        var replica = session.Receiver.View;
        if (!replica.Revision.HasValue || now < nextRoomWorld && followHost == roomWorldFollowingHost) return;
        nextRoomWorld = now + 125;
        var records = replica.Project.Where(entry => entry.Key.StartsWith(roomWorldPrefix!, StringComparison.Ordinal)).ToArray();
        var local = editor.ReadLocalRoomWorld();
        var localWeather = new WorldEdit(local.Weather is { } id ? id : -1, 0);
        var localTime = local.Time is { } stamp ? new WorldEdit(stamp.Second, stamp.Day) : new WorldEdit(-1, 0);
        roomWorldFollowingHost = followHost;
        var weather = Advance(roomWeatherChannel!, localWeather, data => ReadWorldEdit(data, time: false));
        var time = Advance(roomTimeChannel!, localTime, data => ReadWorldEdit(data, time: true));
        var localEnvironment = editor.ReadLocalRoomEnvironment();
        WorldEnvironment? environment = null;
        for (int i = 0; i < roomEnvironmentChannels.Length; i++)
        {
            var pick = EnvironmentFields[i].Pick;
            var localField = localEnvironment == null ? null : pick(localEnvironment);
            var confirmed = Advance(roomEnvironmentChannels[i],
                new EnvironmentEdit(localField?.HasOverrides == true ? localField : null),
                data => ReadEnvironmentEdit(data, pick));
            environment = WorldEnvironment.Overlay(environment, confirmed?.Visuals);
        }
        editor.ApplyRoomWorld(weather is { Value: >= 0 } w ? (byte)w.Value :
            local.Weather.HasValue && !followHost ? null : nativeDutyWeather,
            time is { Value: >= 0 } t ? (t.Value, t.Day) : null, environment: environment);

        T? Advance<T>(WorldChannel<T> channel, T changed, Func<JsonElement, T?> read) where T : class
        {
            if (channel.Write is { IsCompleted: true } finished)
            {
                channel.Write = null;
                if (finished.IsCompletedSuccessfully && finished.Result.Accepted)
                {
                    channel.ConfirmedWriteRevision = finished.Result.ProjectRevision ?? finished.Result.Revision;
                    if (Equals(channel.Pending, channel.Sent)) channel.Pending = null;
                }
                else
                {
                    Observe(finished);
                    channel.RetryAt = now + 700;
                }
            }
            if (!Equals(changed, channel.Local))
            {
                channel.Local = changed;
                if (!followHost) channel.Pending = changed;
            }
            if (followHost) channel.Pending = null;

            string suffix = channel.Suffix;
            bool anyRemote = false;
            long revision = 0;
            T? confirmed = null;
            foreach (var (key, payload) in records)
            {
                if (!key.EndsWith(suffix, StringComparison.Ordinal)) continue;
                if (followHost && !key.EndsWith("-" + Guid.Empty.ToString("N") + suffix, StringComparison.Ordinal)) continue;
                long candidate = replica.ProjectRevisions.GetValueOrDefault(key);
                if (candidate <= revision || !TryReadWorldRecord(payload, layout, out var data) ||
                    read(data) is not { } edit) continue;
                confirmed = edit;
                revision = candidate;
                anyRemote = key != channel.Key;
            }

            if (!followHost && channel.Write == null && channel.Pending is { } pending && now >= channel.RetryAt)
            {
                channel.Sent = pending;
                var placeholder = new SceneObjectEntry
                {
                    Id = channel.Id, Name = channel.Name,
                    Kind = SceneObjectKind.PointLight, Enabled = false
                };
                var metadata = AaaSharedScene.Encode(placeholder, layout);
                var body = System.Text.Json.Nodes.JsonNode.Parse(metadata.GetRawText())!.AsObject();
                body["RoomWorld"] = JsonSerializer.SerializeToNode(pending, WorldJson);
                channel.Write = session.SendLiveObjectAsync(channel.Id, replica.ProjectRevisions.GetValueOrDefault(channel.Key),
                    JsonSerializer.SerializeToElement(body), stop!.Token);
            }
            // Local edits are previewed by the normal world controls while the relay confirms them.
            return followHost ? confirmed : anyRemote && revision >= channel.ConfirmedWriteRevision &&
                channel.Pending == null && channel.Write == null ? confirmed : null;
        }
    }

    private static bool TryReadWorldRecord(JsonElement value, string layout, out JsonElement data)
    {
        data = default;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty("LayoutId", out var scope) &&
            scope.ValueKind == JsonValueKind.String && scope.GetString() == layout &&
            value.TryGetProperty("RoomWorld", out data) && data.ValueKind == JsonValueKind.Object;
    }

    private static WorldEdit? ReadWorldEdit(JsonElement data, bool time)
    {
        if (!data.TryGetProperty(nameof(WorldEdit.Value), out var number) || number.ValueKind != JsonValueKind.Number ||
            !number.TryGetInt32(out int amount) ||
            !data.TryGetProperty(nameof(WorldEdit.Day), out var date) || date.ValueKind != JsonValueKind.Number ||
            !date.TryGetInt32(out int day)) return null;
        if (amount != -1 && (time ? amount is < 0 or >= 86400 || day is < 1 or > 32 : amount is < 1 or > 255))
            return null;
        return new(amount, day);
    }

    private static EnvironmentEdit? ReadEnvironmentEdit(JsonElement data, Func<WorldEnvironment, WorldEnvironment> pick)
    {
        if (!data.TryGetProperty(nameof(EnvironmentEdit.Visuals), out var visuals)) return null;
        if (visuals.ValueKind == JsonValueKind.Null) return new EnvironmentEdit(null);
        if (visuals.ValueKind != JsonValueKind.Object) return null;
        try
        {
            return visuals.Deserialize<WorldEnvironment>(WorldJson) is { HasOverrides: true, IsValid: true } environment &&
                pick(environment) == environment
                ? new EnvironmentEdit(environment) : null;
        }
        catch (JsonException) { return null; }
    }

    private void ClearRoomWorld(bool apply)
    {
        if (roomWorldLayout == null) return;
        if (roomWeatherChannel?.Write is { } weather) Observe(weather);
        if (roomTimeChannel?.Write is { } time) Observe(time);
        foreach (var channel in roomEnvironmentChannels)
            if (channel.Write is { } environment) Observe(environment);
        roomWeatherChannel = null;
        roomTimeChannel = null;
        roomEnvironmentChannels = [];
        roomWorldLayout = null;
        roomWorldPrefix = null;
        nextRoomWorld = 0;
        roomWorldFollowingHost = false;
        editor.ApplyRoomWorld(null, null, apply);
    }
}
