#nullable enable
using System;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Game;

namespace TimelineRecorder.Mirror.Aaa;

// Current visuals on the host's existing actor stream. No native addresses or timeline
// commands cross the wire. The receiving client chooses operations from its local catalog.
public sealed record AaaDutyEffects(
    [property: JsonRequired] Guid Visit,
    [property: JsonRequired] ushort Content,
    [property: JsonRequired] ushort Group,
    [property: JsonRequired] uint[] LayoutIds,
    [property: JsonRequired] ushort[] States)
{
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    internal const int Capacity = 128;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AaaDutyPhase? Phase { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AaaDutyLayerSelection? LayerSelection { get; init; }
    // Missing means this source has no reliable observation. An empty array ends all observed effects.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AaaDutyVfx[]? WorldVfx { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AaaDutyVfx[]? SchedulerVfx { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AaaDutyVfxPulse[]? SchedulerPulses { get; init; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal NativeSceneModel[]? SceneModels { get; init; }
    internal long? PulsesMeasuredAt { get; init; }

    internal AaaDutyEffects AtPublishTime(long now)
    {
        if (PulsesMeasuredAt is not { } measured || now <= measured ||
            SchedulerPulses is not { Length: > 0 } pulses) return this;
        long delay = now - measured;
        if (delay > AaaDutyVfxPulse.RetainMs) return this with { SchedulerPulses = [] };
        return this with
        {
            SchedulerPulses = pulses.Select(pulse => pulse with
                { Effect = pulse.Effect with { AgeMs = pulse.Effect.AgeMs + (int)delay } })
                .Where(pulse => pulse.IsValid).ToArray()
        };
    }

    internal static AaaDutyEffects? Read(JsonElement effects, ushort content)
    {
        if (effects.ValueKind != JsonValueKind.Object ||
            !effects.TryGetProperty(nameof(AaaLiveEffects.DutyEffects), out var data) ||
            data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty(nameof(LayoutIds), out var ids) || ids.ValueKind != JsonValueKind.Array ||
            ids.GetArrayLength() > Capacity ||
            !data.TryGetProperty(nameof(States), out var states) || states.ValueKind != JsonValueKind.Array ||
            ids.GetArrayLength() != states.GetArrayLength()) return null;
        try
        {
            if (data.Deserialize<AaaDutyEffects>(Json) is not { } snapshot || snapshot.Visit == Guid.Empty ||
                snapshot.LayoutIds == null || snapshot.States == null || snapshot.Content != content ||
                content == 0 && (snapshot.Group != 0 || snapshot.Phase != null || snapshot.LayerSelection != null)) return null;
            var phase = snapshot.Phase is { IsValid: true } known ? known : null;
            var selection = snapshot.LayerSelection is { Key: not 0 } layer ? layer : null;
            var models = snapshot.SceneModels is { Length: <= RoomNativeSceneModels.Capacity } captured &&
                captured.All(model => model is { IsValid: true }) &&
                captured.Select(model => model.Key).Distinct().Count() == captured.Length ? captured : null;
            var vfx = ValidateEffects(snapshot.WorldVfx, AaaDutyVfx.Capacity, scheduler: false);
            var scheduler = ValidateEffects(snapshot.SchedulerVfx, AaaDutyVfx.SchedulerCapacity, scheduler: true);
            var pulses = scheduler != null && snapshot.SchedulerPulses is { Length: <= AaaDutyVfxPulse.Capacity } recent &&
                recent.All(item => item is { IsValid: true } &&
                    !scheduler.Any(active => active.Instance == item.Effect.Instance)) &&
                recent.Select(item => item.Effect.Instance).Distinct().Count() == recent.Length ? recent : null;
            if (snapshot.Group == 0 && snapshot.LayoutIds.Length == 0 && phase == null && selection == null &&
                vfx == null && scheduler == null && models == null)
                return null;
            if (snapshot.Group == 0 ? snapshot.LayoutIds.Length != 0 : !snapshot.LayoutIds.Any(id => id != 0)) return null;
            return snapshot with
            {
                Phase = phase, LayerSelection = selection, WorldVfx = vfx, SchedulerVfx = scheduler, SchedulerPulses = pulses,
                SceneModels = models
            };
        }
        catch (JsonException) { return null; }
    }

    private static AaaDutyVfx[]? ValidateEffects(AaaDutyVfx[]? seen, int capacity, bool scheduler) =>
        seen != null && seen.Length <= capacity &&
        seen.All(item => item is { IsValid: true } && item.AgeMs.HasValue == scheduler) &&
        seen.Select(item => item.Instance).Distinct().Count() == seen.Length ? seen : null;
}

// The field is present for an installation with distinguishable structural stages.
public sealed record AaaDutyLayerSelection([property: JsonRequired] uint? Key);

public sealed record AaaDutyVfxPulse([property: JsonRequired] AaaDutyVfx Effect, [property: JsonRequired] int DurationMs)
{
    internal const int Capacity = 8;
    internal const int MaxDurationMs = 450;
    internal const int RetainMs = 750;
    internal bool IsValid => Effect is { IsValid: true, AgeMs: int age } &&
        DurationMs is > 0 and <= MaxDurationMs && age >= DurationMs && age - DurationMs <= RetainMs;
}

public sealed record AaaDutyVfx([property: JsonRequired] ulong Instance, [property: JsonRequired] uint Generation,
    [property: JsonRequired] string Asset, [property: JsonRequired] Vector3 Position,
    [property: JsonRequired] Quaternion Rotation, [property: JsonRequired] Vector3 Scale,
    [property: JsonRequired] float Speed, [property: JsonRequired] Vector4 Tint)
{
    internal const int Capacity = 24;
    internal const int SchedulerCapacity = 16;
    internal const int MaxAgeMs = 60_000;
    internal const int MaxPathLength = 240;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AgeMs { get; init; }

    internal bool IsValid => Instance != 0 && Generation != 0 && Asset is { Length: <= MaxPathLength } &&
        AaaMirrorPayloads.IsVfxResource(Asset) && AaaMirrorPayloads.Finite(Position, 100000) &&
        AaaMirrorPayloads.Finite(Scale, 1000) && Rotation.LengthSquared() is > .98f and < 1.02f &&
        Speed is >= 0 and <= 16 && AaaMirrorPayloads.Finite(new(Tint.X, Tint.Y, Tint.Z), 64) &&
        Tint.W is > 0 and <= 64 && (AgeMs is null or >= 0 and <= MaxAgeMs);

    internal static bool Same(AaaDutyVfx[]? left, AaaDutyVfx[]? right) =>
        left == null ? right == null : right != null && left.AsSpan().SequenceEqual(right);
}

public readonly record struct AaaDutyFestival(
    [property: JsonRequired] ushort Id, [property: JsonRequired] ushort Stage);

public sealed record AaaDutyPhase([property: JsonRequired] byte Weather, ushort? TerritoryBgm,
    [property: JsonRequired] AaaDutyFestival[] Festivals)
{
    internal bool IsValid => Weather != 0 && TerritoryBgm != 0 && Festivals is { Length: <= 8 } &&
        Festivals.All(festival => festival.Id != 0) &&
        Festivals.Zip(Festivals.Skip(1), (a, b) => a.Id < b.Id).All(ordered => ordered);

    internal static bool Same(AaaDutyPhase? left, AaaDutyPhase? right) =>
        left == null ? right == null : right != null && left.Weather == right.Weather &&
        left.TerritoryBgm == right.TerritoryBgm && left.Festivals.AsSpan().SequenceEqual(right.Festivals);
}

internal sealed record AaaHostDutyEffects(string Layout, AaaDutyEffects Effects)
{
    internal long? SampleAt { get; set; }
    internal double? PresentationAt { get; set; }
}

public sealed partial class AaaMirrorRoomSession
{
    private const double DutyPresentationDelayMs = 500;
    private MirrorActorSubscriberSession.ScenePresentation? preparedDutyScene;
    private (Guid Role, long Sequence, long ProfileRevision)? lastDutyFrame;
    private AaaHostDutyEffects? bufferedDutyEffects;

    internal (Guid Role, AaaDutyEffects Snapshot)? PublishedDutyEffects { private get; set; }

    internal void PrepareDutyScene(DateTimeOffset relayTime, bool viewing)
    {
        preparedDutyScene = viewing ? Receiver.DiagnosticsSubscriber.PrepareScene(relayTime,
            view => FindHostDutyLayout(view)?.Role, DutyPresentationDelayMs) : null;
    }

    internal bool IsDutyActorDue(Guid role, string? receiveLayout)
    {
        if (preparedDutyScene is not { } scene || !FollowsDutyClock(Receiver.View, role, receiveLayout)) return true;
        return scene.Sample is { } sample && Receiver.DiagnosticsSubscriber.HasStateAt(role, sample.At);
    }

    internal static bool FollowsDutyClock(MirrorReplicaView view, Guid role, string? layout) =>
        layout != null && view.Actors.TryGetValue(role, out var actor) && actor.Profile.OwnerId == Guid.Empty &&
        AaaMirrorActorReceiver.ReadDutyIdentity(actor.Profile.Data) is { Environment: true } &&
        AaaMirrorActorReceiver.MatchesDutyLayout(actor.Profile, layout);

    private MirrorMotionBuffer.Sample? ReadDutySceneSample(Guid role) =>
        preparedDutyScene is { } scene ? scene.ClockRole == role && scene.Sample is { } buffered
            ? MirrorActorPlayback.SelectFrame(buffered) : null
            : Receiver.DiagnosticsSubscriber.ReadBufferedActorSample(role);

    internal AaaHostDutyEffects? ReadHostDutyEffects()
    {
        if (Host != null || Receiver.Completion.IsCompleted ||
            (preparedDutyScene.HasValue ? FindHostDutyLayout(Receiver.View) :
                FindHostSceneLayout(Receiver.View)) is not { } host ||
            ReadDutySceneSample(host.Role) is not { } sample)
        {
            lastDutyFrame = null;
            bufferedDutyEffects = null;
            return null;
        }
        var key = (host.Role, sample.Sequence, host.ProfileRevision);
        if (lastDutyFrame != key)
        {
            lastDutyFrame = key;
            var effects = AaaDutyEffects.Read(sample.Frame.Effects, host.Content);
            if (effects == null) bufferedDutyEffects = null;
            else if (bufferedDutyEffects is not { } prior || prior.Layout != host.Layout ||
                prior.Effects.Visit != effects.Visit || prior.Effects.Content != effects.Content ||
                prior.Effects.Group != effects.Group || !prior.Effects.LayoutIds.AsSpan().SequenceEqual(effects.LayoutIds) ||
                !prior.Effects.States.AsSpan().SequenceEqual(effects.States) || !AaaDutyPhase.Same(prior.Effects.Phase, effects.Phase) ||
                prior.Effects.LayerSelection != effects.LayerSelection ||
                !AaaDutyVfx.Same(prior.Effects.WorldVfx, effects.WorldVfx) ||
                !AaaDutyVfx.Same(prior.Effects.SchedulerVfx, effects.SchedulerVfx) ||
                !SamePulses(prior.Effects.SchedulerPulses, effects.SchedulerPulses) ||
                !SameModels(prior.Effects.SceneModels, effects.SceneModels))
                bufferedDutyEffects = new(host.Layout, effects);
            if (bufferedDutyEffects is { } buffered) buffered.SampleAt = sample.At;
        }
        if (bufferedDutyEffects is { } scene) scene.PresentationAt = preparedDutyScene?.Sample?.At;
        return bufferedDutyEffects;
    }

    private static bool SameModels(NativeSceneModel[]? previous, NativeSceneModel[]? current) =>
        previous == null ? current == null : current != null && previous.AsSpan().SequenceEqual(current);

    private static bool SamePulses(AaaDutyVfxPulse[]? previous, AaaDutyVfxPulse[]? current) =>
        previous == null ? current == null : current != null && previous.AsSpan().SequenceEqual(current);

    private static (Guid Role, long ProfileRevision, string Layout, ushort Content)? FindHostSceneLayout(MirrorReplicaView view)
    {
        (Guid, long, string, ushort)? source = null;
        foreach (var (role, stream) in view.Actors)
        {
            var profile = stream.Profile;
            if (profile.OwnerId != Guid.Empty || profile.Data.ValueKind != JsonValueKind.Object ||
                !profile.Data.TryGetProperty("localPlayer", out var player) || player.ValueKind != JsonValueKind.True ||
                !profile.Data.TryGetProperty("layoutId", out var value) || value.ValueKind != JsonValueKind.String ||
                value.GetString() is not { Length: > 0 } layout ||
                profile.Data.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True) continue;
            if (source != null) return null;
            ushort content = AaaMirrorActorReceiver.ReadDutyIdentity(profile.Data)?.ContentId ?? 0;
            source = (role, profile.Revision, layout, content);
        }
        return source;
    }

    internal static (Guid Role, long ProfileRevision, string Layout, ushort Content)? FindHostDutyLayout(MirrorReplicaView view)
    {
        (Guid, long, string, ushort)? source = null;
        foreach (var (role, stream) in view.Actors)
        {
            var profile = stream.Profile;
            if (profile.OwnerId != Guid.Empty ||
                AaaMirrorActorReceiver.ReadDutyIdentity(profile.Data) is not { Environment: false } duty ||
                !profile.Data.TryGetProperty("layoutId", out var value) || value.ValueKind != JsonValueKind.String ||
                value.GetString() is not { Length: > 0 } layout ||
                profile.Data.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True) continue;
            if (source != null) return null;
            source = (role, profile.Revision, layout, duty.ContentId);
        }
        return source;
    }
}
