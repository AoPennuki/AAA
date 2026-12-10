#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
        internal long LocalCommand;
        internal long ConfirmedWriteRevision;
        internal Task<MirrorWriteResult>? Write;
    }

    private sealed record WorldEdit(int Value, int Day)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RoomWorldPlayback? Playback { get; init; }
    }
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
    private bool roomWorldSeeded;
    private long roomWorldSeedDeadline;
    private byte? hostAmbientWeather;
    private WorldEdit? hostAmbientTime;
    private (RoomWorldPlaybackSource Source, WorldEdit Edit)? localTimeProgram, localWeatherProgram;
    private WorldEdit? roomConfirmedWeather, roomConfirmedTime;
    private WorldEnvironment? roomConfirmedEnvironment;
    private (long Local, double Relay)? roomWorldClock;
    private long roomWorldUtcOffset;
    private (byte? Weather, (int Second, int Day)? Time, WorldEnvironment? Environment) lastRoomWorldOutput;

    private bool AdvanceRoomWorld(AaaMirrorRoomSession session, string? layout, long now, bool seedFromHost)
    {
        if (layout == null) { ClearRoomWorld(apply: false); return false; }
        if (roomWorldLayout != layout)
        {
            ClearRoomWorld(apply: false);
            roomWorldLayout = layout;
            roomWorldSeedDeadline = now + 6000;
            roomWorldUtcOffset = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - now;
            string map = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(layout)))[..16];
            string prefix = WorldRecordPrefix + map + "-" + session.Member.Id.ToString("N");
            roomWorldPrefix = AaaSharedScene.Key(WorldRecordPrefix + map + "-");
            roomWeatherChannel = new(prefix, "-w", "房间天气", new(-1, 0));
            roomTimeChannel = new(prefix, "-t", "房间时间", new(-1, 0));
            roomEnvironmentChannels = Array.ConvertAll(EnvironmentFields,
                field => new WorldChannel<EnvironmentEdit>(prefix, "-e-" + field.Key, "房间环境", new(null)));
        }
        if (session.Member.TryReadRelayTime(out double networkClock)) roomWorldClock = (now, networkClock);
        double? relayNow = roomWorldClock is { } known ? known.Relay + (now - known.Local) : null;
        var replica = session.Receiver.View;
        bool followHost = seedFromHost && !roomWorldSeeded && now < roomWorldSeedDeadline;
        if (!replica.Revision.HasValue) return followHost;
        if (now < nextRoomWorld && followHost == roomWorldFollowingHost)
        {
            PresentWorld(refresh: false);
            return followHost;
        }
        nextRoomWorld = now + 125;
        var records = replica.Project.Where(entry => entry.Key.StartsWith(roomWorldPrefix!, StringComparison.Ordinal)).ToArray();
        var local = editor.ReadLocalRoomWorld();
        if (session.Host != null)
        {
            var native = editor.ReadNativeRoomWorld();
            hostAmbientWeather = native.Weather ?? hostAmbientWeather;
            if (native.Time is { } stamp && (hostAmbientTime == null || stamp.Day != hostAmbientTime.Day))
            {
                var clock = new RoomWorldPlayback((long?)relayNow ?? now + roomWorldUtcOffset, 0, 1, 0, false,
                    [new(0, stamp.Second, stamp.Day, 1440d / 4200d)]) { UsesUtcClock = !relayNow.HasValue };
                hostAmbientTime = new(stamp.Second, stamp.Day) { Playback = clock };
            }
        }
        var localWeather = CaptureLocal(time: false, new((local.Weather ?? hostAmbientWeather) is byte id ? id : -1, 0),
            ref localWeatherProgram, roomWeatherChannel!);
        var localTime = CaptureLocal(time: true, local.Time is { } authoredTime ? new(authoredTime.Second, authoredTime.Day) :
            hostAmbientTime ?? new(-1, 0), ref localTimeProgram, roomTimeChannel!);
        roomWorldFollowingHost = followHost;
        roomConfirmedWeather = Advance(roomWeatherChannel!, localWeather, data => ReadWorldEdit(data, time: false),
            editor.ReadRoomWorldEdit(time: false));
        roomConfirmedTime = Advance(roomTimeChannel!, localTime, data => ReadWorldEdit(data, time: true),
            editor.ReadRoomWorldEdit(time: true));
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
        roomConfirmedEnvironment = environment;
        PresentWorld(refresh: true);
        if (followHost)
        {
            string prefix = roomWorldPrefix + Guid.Empty.ToString("N");
            roomWorldSeeded = replica.Project.ContainsKey(prefix + "-w") &&
                replica.Project.ContainsKey(prefix + "-t") &&
                roomEnvironmentChannels.All(channel => replica.Project.ContainsKey(prefix + channel.Suffix));
        }
        return followHost;

        WorldEdit CaptureLocal(bool time, WorldEdit manual, ref (RoomWorldPlaybackSource Source, WorldEdit Edit)? localProgram,
            WorldChannel<WorldEdit> channel)
        {
            if (editor.ReadsWorldFromRoomDirector(time)) return channel.Local;
            if (editor.ReadRoomWorldPlayback(time) is not { } source)
            {
                localProgram = null;
                return manual;
            }
            if (localProgram is { } previous && previous.Source == source) return previous.Edit;
            // Older relays omit the roster clock. The command records its source clock so every client uses the same basis.
            var program = editor.CaptureRoomWorldPlayback(source, (long?)relayNow ?? now + roomWorldUtcOffset, time)
                with { UsesUtcClock = !relayNow.HasValue };
            WorldEdit edit = manual;
            if (program.IsValid(time)) edit = manual with { Playback = program };
            else log.Warning("AAA room world {Channel} playback cannot publish the current track.", time ? "time" : "weather");
            localProgram = (source, edit);
            return edit;
        }

        void PresentWorld(bool refresh)
        {
            var weather = editor.ReadsWorldFromRoomDirector(time: false) ? null : Sample(roomConfirmedWeather, time: false);
            var time = editor.ReadsWorldFromRoomDirector(time: true) ? null : Sample(roomConfirmedTime, time: true);
            byte? weatherId = weather is { Value: >= 0 } w ? (byte)w.Value : null;
            (int Second, int Day)? timeOfDay = time is { Value: >= 0 } t ? (t.Value, t.Day) : null;
            var output = (weatherId, timeOfDay, roomConfirmedEnvironment);
            if (refresh || output != lastRoomWorldOutput)
                editor.ApplyRoomWorld(output.weatherId, output.timeOfDay, environment: output.roomConfirmedEnvironment);
            lastRoomWorldOutput = output;
        }

        (int Value, int Day)? Sample(WorldEdit? edit, bool time)
        {
            if (edit == null) return null;
            if (edit.Playback is { } playback &&
                (playback.UsesUtcClock ? now + roomWorldUtcOffset : relayNow) is double clock)
                return playback.Sample(clock, time);
            return (edit.Value, edit.Day);
        }

        T? Advance<T>(WorldChannel<T> channel, T changed, Func<JsonElement, T?> read, long command = 0) where T : class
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
            if (session.Host != null && channel.ConfirmedWriteRevision == 0 &&
                channel.Write == null && channel.Pending == null)
                channel.Pending = changed;
            if (!Equals(changed, channel.Local) || command != channel.LocalCommand)
            {
                channel.Local = changed;
                channel.LocalCommand = command;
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
            return followHost ? confirmed : (anyRemote ||
                confirmed is WorldEdit { Playback: not null } && !ReferenceEquals(channel.Local, hostAmbientTime)) &&
                revision >= channel.ConfirmedWriteRevision && channel.Pending == null && channel.Write == null
                ? confirmed : null;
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
        if (!data.TryGetProperty(nameof(WorldEdit.Playback), out var playback)) return new(amount, day);
        if (playback.ValueKind != JsonValueKind.Object) return null;
        try
        {
            return playback.Deserialize<RoomWorldPlayback>(WorldJson) is { } program && program.IsValid(time)
                ? new(amount, day) { Playback = program } : null;
        }
        catch (JsonException) { return null; }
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
        roomWorldFollowingHost = roomWorldSeeded = false;
        roomWorldSeedDeadline = 0;
        hostAmbientWeather = null;
        hostAmbientTime = null;
        localTimeProgram = localWeatherProgram = null;
        roomConfirmedWeather = roomConfirmedTime = null;
        roomConfirmedEnvironment = null;
        roomWorldClock = null;
        lastRoomWorldOutput = default;
        editor.ApplyRoomWorld(null, null, apply);
    }
}
