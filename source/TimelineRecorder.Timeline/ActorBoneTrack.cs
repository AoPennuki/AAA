#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace TimelineRecorder.Timeline;

// Matches Brio's BonePoseInfoId identity: equal names in different partials
// or equipment skeletons identify different bones.
public enum ActorBoneSlot { Character, MainHand, OffHand, Prop, Ornament }

public readonly record struct ActorBoneId(string Name, int Partial, ActorBoneSlot Slot);

public sealed record ActorBoneTakeRange(string Id, float StartTime, float EndTime);

// Channels describe the bone's local transform relative to its parent.
public readonly record struct ActorBoneAdjustment(Vector3? Position, Quaternion? Rotation, Vector3? Scale)
{
    internal static readonly ActorBoneAdjustment Identity = new(Vector3.Zero, Quaternion.Identity, Vector3.One);
    internal bool IsEmpty => Position == null && Rotation == null && Scale == null;

    internal ActorBoneAdjustment Overlay(ActorBoneAdjustment next) =>
        new(next.Position ?? Position, next.Rotation ?? Rotation, next.Scale ?? Scale);

    internal ActorBoneAdjustment Without(ActorBoneAdjustment channels) =>
        new(channels.Position.HasValue ? null : Position, channels.Rotation.HasValue ? null : Rotation,
            channels.Scale.HasValue ? null : Scale);

    internal ActorBoneAdjustment ForChannels(ActorBoneAdjustment channels) =>
        new(channels.Position.HasValue ? Position : null, channels.Rotation.HasValue ? Rotation : null,
            channels.Scale.HasValue ? Scale : null);

    internal ActorBoneAdjustment Normalize()
    {
        if (!Finite(Position) || !Finite(Scale)) throw new InvalidDataException("Invalid bone translation or scale.");
        if (Rotation is not { } rotation) return this;
        float length = rotation.LengthSquared();
        if (!float.IsFinite(length) || length < 1e-8f) throw new InvalidDataException("Invalid bone rotation.");
        return this with { Rotation = Quaternion.Normalize(rotation) };
    }

    private static bool Finite(Vector3? v) =>
        v is not { } value || (float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z));
}

public sealed record ActorBoneKeyframe(float Time, ActorBoneAdjustment Value, KeyframeInterpolationMode Interpolation = KeyframeInterpolationMode.Smooth)
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public ActorBoneAdjustment? SourceRest { get; init; }
    public ActorBoneAdjustment? BasePose { get; init; }
    // A keyed body pose also observed the native values of its still-unedited channels.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsBodyPoseSnapshot { get; init; }

    internal ActorBoneAdjustment ValueFor(ActorBoneAdjustment? targetRest) =>
        SourceRest is { } source && targetRest is { } target ? ActorBoneRetarget.Apply(Value, source, target) : Value;

    internal ActorBoneAdjustment BasePoseFor(ActorBoneAdjustment? targetRest)
    {
        var source = SourceRest;
        var value = BasePose ?? source ?? targetRest ?? default;
        return source is { } sourceRest && targetRest is { } destinationRest
            ? ActorBoneRetarget.Apply(value, sourceRest, destinationRest)
            : value;
    }
}

public sealed class ActorBoneTrack
{
    public ActorBoneId Bone { get; set; }
    public bool RenderedCapture { get; set; }
    public string RenderedTakeId { get; set; } = string.Empty;
    public List<ActorBoneKeyframe> Keyframes { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    private List<ActorBoneKeyframe>? positionChannel;
    [System.Text.Json.Serialization.JsonIgnore]
    private List<ActorBoneKeyframe>? rotationChannel;
    [System.Text.Json.Serialization.JsonIgnore]
    private List<ActorBoneKeyframe>? scaleChannel;
    [System.Text.Json.Serialization.JsonIgnore]
    private int indexedKeyCount = -1;
    [System.Text.Json.Serialization.JsonIgnore]
    private (List<ActorBoneKeyframe>? Keys, int Count, bool Portable, bool Local) keyKinds;
    private ActorBoneTrack? portableSamples;
    private ActorBoneTrack? localSamples;
    [System.Text.Json.Serialization.JsonIgnore]
    private int mutationVersion;
    private (List<ActorBoneKeyframe>? Keys, int Count, bool Present) bodySnapshotIndex;

    private bool HasBodySnapshots
    {
        get
        {
            if (bodySnapshotIndex.Keys != Keyframes || bodySnapshotIndex.Count != Keyframes.Count)
                bodySnapshotIndex = (Keyframes, Keyframes.Count, Keyframes.Exists(static key => key.IsBodyPoseSnapshot));
            return bodySnapshotIndex.Present;
        }
    }

    internal bool ContainsSourceRest
    {
        get
        {
            if (keyKinds.Keys != Keyframes || keyKinds.Count != Keyframes.Count)
            {
                keyKinds = (Keyframes, Keyframes.Count, Keyframes.Exists(static k => k.SourceRest.HasValue),
                    Keyframes.Exists(static k => !k.SourceRest.HasValue));
                localSamples = portableSamples = null;
            }
            return keyKinds.Portable;
        }
    }

    // Raw keys belong to the recorded partial. A key with a source reference can follow
    // a unique matching partial, but only while that destination publishes a reference.
    internal ActorBoneTrack? PlaybackKeys(ActorBoneId destination, ActorBoneAdjustment? reference)
    {
        bool exact = Bone == destination;
        if (exact && reference.HasValue) return this;
        if (!exact && reference == null) return null;
        if (!ContainsSourceRest) return exact ? this : null;
        if (!keyKinds.Local) return exact ? null : this;
        return exact ? localSamples ??= Subset(false) : portableSamples ??= Subset(true);

        ActorBoneTrack Subset(bool portable) => new()
        {
            Bone = Bone, RenderedCapture = RenderedCapture, RenderedTakeId = RenderedTakeId,
            Keyframes = Keyframes.FindAll(k => k.SourceRest.HasValue == portable),
        };
    }
    internal int MutationVersion => mutationVersion;

    internal ActorBoneTrack Clone() => new()
    {
        Bone = Bone,
        RenderedCapture = RenderedCapture,
        RenderedTakeId = RenderedTakeId,
        Keyframes = new(Keyframes),
    };

    internal void Normalize()
    {
        if (string.IsNullOrWhiteSpace(Bone.Name) || Bone.Partial < 0 || !Enum.IsDefined(Bone.Slot))
            throw new InvalidDataException("Invalid actor bone identity.");
        if (!RenderedCapture && !string.IsNullOrEmpty(RenderedTakeId))
            throw new InvalidDataException("Only rendered bone tracks can reference a rendered Take.");
        Keyframes ??= new();
        var times = new HashSet<float>();
        for (int i = 0; i < Keyframes.Count; i++)
        {
            var key = Keyframes[i];
            if (key == null || !float.IsFinite(key.Time) || key.Time < 0 || !times.Add(key.Time) ||
                key.Value.IsEmpty || !Enum.IsDefined(key.Interpolation))
                throw new InvalidDataException("Invalid or duplicate actor bone keyframe.");
            Keyframes[i] = key with { Value = key.Value.Normalize(), SourceRest = key.SourceRest?.Normalize() };
            if (key.BasePose is { } basePose) Keyframes[i] = Keyframes[i] with { BasePose = basePose.Normalize() };
        }
        Keyframes.Sort(static (left, right) => left.Time.CompareTo(right.Time));
        InvalidateSampleIndex();
    }

    internal void InvalidateSampleIndex()
    {
        mutationVersion++;
        positionChannel = null;
        rotationChannel = null;
        scaleChannel = null;
        indexedKeyCount = -1;
        keyKinds = default;
        localSamples = portableSamples = null;
        bodySnapshotIndex = default;
    }

    // Each channel uses only the keys that edit that channel. Before its first
    // key a channel is absent so the active animation retains control.
    public ActorBoneAdjustment Sample(float time) => Sample(time, null);

    internal ActorBoneAdjustment Sample(float time, ActorBoneAdjustment? targetRest, bool requireTargetRest = false)
    {
        if (!float.IsFinite(time) || time < 0) return default;
        if (requireTargetRest && targetRest == null && ContainsSourceRest)
            return PlaybackKeys(Bone, null)?.Sample(time, null) ?? default;
        if (RenderedCapture && targetRest == null)
        {
            EnsureSampleIndex();
            return new(
                SampleChannel(positionChannel!, time, static key => key.Value.Position, Vector3.Lerp),
                SampleChannel(rotationChannel!, time, static key => key.Value.Rotation, Quaternion.Slerp),
                SampleChannel(scaleChannel!, time, static key => key.Value.Scale, Vector3.Lerp));
        }
        ActorBoneAdjustment Value(ActorBoneKeyframe key) => key.ValueFor(targetRest);
        ActorBoneAdjustment Start(ActorBoneKeyframe key) => key.BasePoseFor(targetRest);
        if (!RenderedCapture)
        {
            bool snapshots = HasBodySnapshots;
            return new(
                SampleChannel(Keyframes, time, key => Value(key).Position, Vector3.Lerp, snapshots ? key => Start(key).Position : null),
                SampleChannel(Keyframes, time, key => Value(key).Rotation, Quaternion.Slerp, snapshots ? key => Start(key).Rotation : null),
                SampleChannel(Keyframes, time, key => Value(key).Scale, Vector3.Lerp, snapshots ? key => Start(key).Scale : null));
        }
        EnsureSampleIndex();
        return new(
            SampleChannel(positionChannel!, time, key => Value(key).Position, Vector3.Lerp),
            SampleChannel(rotationChannel!, time, key => Value(key).Rotation, Quaternion.Slerp),
            SampleChannel(scaleChannel!, time, key => Value(key).Scale, Vector3.Lerp));
    }

    internal ActorBoneAdjustment SampleBasePose(float time, ActorBoneAdjustment? targetRest)
    {
        bool snapshots = !RenderedCapture && HasBodySnapshots;
        ActorBoneAdjustment Base(ActorBoneKeyframe key) => key.BasePoseFor(targetRest).ForChannels(key.Value);
        if (!RenderedCapture)
            return new(
                SampleChannel(Keyframes, time, key => Base(key).Position, Vector3.Lerp, snapshots ? key => key.BasePoseFor(targetRest).Position : null),
                SampleChannel(Keyframes, time, key => Base(key).Rotation, Quaternion.Slerp, snapshots ? key => key.BasePoseFor(targetRest).Rotation : null),
                SampleChannel(Keyframes, time, key => Base(key).Scale, Vector3.Lerp, snapshots ? key => key.BasePoseFor(targetRest).Scale : null));
        EnsureSampleIndex();
        return new(
            SampleChannel(positionChannel!, time, key => Base(key).Position, Vector3.Lerp),
            SampleChannel(rotationChannel!, time, key => Base(key).Rotation, Quaternion.Slerp),
            SampleChannel(scaleChannel!, time, key => Base(key).Scale, Vector3.Lerp));
    }

    private void EnsureSampleIndex()
    {
        if (indexedKeyCount == Keyframes.Count && positionChannel != null && rotationChannel != null && scaleChannel != null) return;
        positionChannel = Keyframes.Where(static key => key.Value.Position.HasValue).ToList();
        rotationChannel = Keyframes.Where(static key => key.Value.Rotation.HasValue).ToList();
        scaleChannel = Keyframes.Where(static key => key.Value.Scale.HasValue).ToList();
        indexedKeyCount = Keyframes.Count;
    }

    internal const float KeyMergeTolerance = .0005f;

    internal int FindNearestKey(float time)
    {
        if (Keyframes.Count == 0) return -1;
        int nearest = FirstKeyAtOrAfter(Keyframes, time);
        // Equal distances consistently select the earlier key across all bones in a body set.
        if (nearest > 0 && (nearest == Keyframes.Count || time - Keyframes[nearest - 1].Time <= Keyframes[nearest].Time - time))
            nearest--;
        return Math.Abs(Keyframes[nearest].Time - time) < KeyMergeTolerance ? nearest : -1;
    }

    internal static int FirstKeyAtOrAfter(IReadOnlyList<ActorBoneKeyframe> keys, float time)
    {
        int low = 0, high = keys.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (keys[middle].Time < time) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static T? SampleChannel<T>(IReadOnlyList<ActorBoneKeyframe> keys, float time,
        Func<ActorBoneKeyframe, T?> channel, Func<T, T, float, T> interpolate,
        Func<ActorBoneKeyframe, T?>? observed = null) where T : struct
    {
        if (keys.Count == 0) return null;
        T? previous = null;
        float previousTime = 0;
        T? neutral = null;
        float neutralTime = 0;
        int low = FirstKeyAtOrAfter(keys, time);

        for (int i = low - 1; i >= 0; i--)
        {
            var key = keys[i];
            if (channel(key) is { } prior)
            {
                previous = prior;
                previousTime = key.Time;
                break;
            }
            if (neutral == null && key.IsBodyPoseSnapshot && key.BasePose.HasValue && observed?.Invoke(key) is { } basis)
            {
                neutral = basis;
                neutralTime = key.Time;
            }
        }

        if (low < keys.Count && keys[low].Time == time && channel(keys[low]) is { } exact)
            return exact;

        for (int i = low; i < keys.Count; i++)
        {
            var key = keys[i];
            if (channel(key) is { } next)
            {
                if (key.Interpolation == KeyframeInterpolationMode.Cut) return previous;
                if (previous is { } start) return interpolate(start, next, (time - previousTime) / (key.Time - previousTime));
                return neutral is { } from ? interpolate(from, next, (time - neutralTime) / (key.Time - neutralTime)) : null;
            }
            // Only the last observed body pose before a channel's first smooth key
            // starts that transition. Earlier playback and never-edited channels stay native.
            if (previous == null && key.IsBodyPoseSnapshot && key.BasePose.HasValue && observed?.Invoke(key) is { } basis)
            {
                if (key.Time > time) return null;
                neutral = basis;
                neutralTime = key.Time;
            }
        }

        return previous;
    }
}
