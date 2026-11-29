#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

internal enum MirrorSourceProgress { Layout, Appearance, ActorState, Publishing }

// One explicitly selected role in a shared publisher session. Advance, SetRig and disposal start on the controller thread.
public sealed class AaaMirrorActorFeed : IAsyncDisposable
{
    private static readonly TimeSpan CueLifetime = TimeSpan.FromSeconds(10);
    private const int MinimumRelayCueMilliseconds = 50;
    private const int MaxPendingCues = 256;
    private const int MaxActorStateBytes = 40 * 1024;
    private sealed record PendingCue(long CapturedAt, Func<long, long, MirrorActorCue> Create, bool RetainUntilSent);

    private readonly IMirrorActorPublisher publisher;
    private readonly AaaMirrorActorSource source;
    private readonly TimeProvider clock;
    private readonly TimeSpan frameInterval;
    private readonly Queue<PendingCue> cues = new();
    private readonly Dictionary<(uint Slot, bool Blend), string> animationInstances = new();
    private readonly Dictionary<string, AaaActiveVfx> vfxInstances = new(StringComparer.Ordinal);
    private (string Id, ActorBoneId[] Bones) rig;
    private MirrorActorProfile? profile;
    private string? observedLayout;
    private bool layoutLoaded;
    private bool refreshProfile;
    private bool seedVfx = true;
    private bool hasVfxSnapshot;
    private long profileReadAt;
    private long? lastAttempt;
    private Task? sending;
    private MirrorWriteResult? lastWrite;
    private Exception? fault;
    private bool disposed;

    public AaaMirrorActorFeed(MirrorActorPublisherSession publisher, AaaMirrorActorSource source, Guid roleId,
        string rigId, IReadOnlyList<ActorBoneId> bones, int updatesPerSecond = 20, TimeProvider? clock = null)
        : this((IMirrorActorPublisher)publisher, source, roleId, rigId, bones, updatesPerSecond, clock)
    {
    }

    internal AaaMirrorActorFeed(IMirrorActorPublisher publisher, AaaMirrorActorSource source, Guid roleId,
        string rigId, IReadOnlyList<ActorBoneId> bones, int updatesPerSecond = 20, TimeProvider? clock = null)
    {
        if (roleId == Guid.Empty) throw new ArgumentException("A shared role ID is required.", nameof(roleId));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(updatesPerSecond);
        this.publisher = publisher;
        this.source = source;
        this.clock = clock ?? TimeProvider.System;
        RoleId = roleId;
        frameInterval = TimeSpan.FromSeconds(1.0 / updatesPerSecond);
        SetRig(rigId, bones);
        source.AnimationDispatched += OnAnimationDispatched;
        source.VfxChanged += OnVfxChanged;
    }

    internal bool EditableRoot { get; init; }
    internal MirrorActorPublisherSession? LivePublisher { get; init; }
    private sealed record LiveSample(MirrorActorProfile Profile, MirrorActorFrame Frame, PendingCue[] Cues);
    private readonly object liveGate = new();
    private LiveSample? latest;
    private readonly Queue<LiveSample> reliableSamples = new();
    private bool draining;
    private long? nextLiveCaptureAt;
    private long liveSent;
    private long liveAccepted;
    internal (long Sent, long Accepted) ReadLiveCounts() =>
        (Interlocked.Read(ref liveSent), Interlocked.Read(ref liveAccepted));

    private void QueueLive(LiveSample sample)
    {
        lock (liveGate)
        {
            if (sample.Cues.Length == 0) latest = sample;
            else
            {
                if (reliableSamples.Count >= 64)
                {
                    Volatile.Write(ref fault, new IOException("The relay cannot keep up with the actor event stream."));
                    return;
                }
                reliableSamples.Enqueue(sample);
                latest = null;
            }
            if (draining) return;
            draining = true;
            sending = Task.Run(DrainLiveAsync);
        }
    }

    private async Task DrainLiveAsync()
    {
        try
        {
            while (true)
            {
                LiveSample next;
                lock (liveGate)
                {
                    if (reliableSamples.TryDequeue(out var reliable)) next = reliable;
                    else if (latest is { } pending) { next = pending; latest = null; }
                    else { draining = false; return; }
                }
                if (Fault != null) return;
                if (next.Cues.Length == 0)
                {
                    if (await LivePublisher!.PublishLiveAsync(next.Profile, BoundSize(next.Profile, next.Frame), receipt =>
                    {
                        if (receipt.Accepted) Interlocked.Increment(ref liveAccepted);
                        Volatile.Write(ref lastWrite, receipt);
                    }).ConfigureAwait(false)) Interlocked.Increment(ref liveSent);
                }
                else await SendAsync(next.Profile, next.Frame, next.Cues).ConfigureAwait(false);
            }
        }
        catch (Exception error) { Volatile.Write(ref fault, error); }
    }
    public Guid RoleId { get; }
    public MirrorWriteResult? LastWrite => Volatile.Read(ref lastWrite);
    internal ActorRootKeyframe? LastNativeRoot => source.LastNativeRoot;
    internal MirrorActorRoot? LastWireRoot => source.LastWireRoot;
    internal MirrorSourceProgress Progress { get; private set; }
    internal MirrorActorReadStatus ReadStatus => source.ReadStatus;
    internal bool BindingIsCurrent => source.BindingIsCurrent;
    internal bool HasBinding => source.HasBinding;
    public Exception? Fault => Volatile.Read(ref fault) ?? publisher.Fault;

    public void SetRig(string rigId, IReadOnlyList<ActorBoneId> bones)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(rigId);
        rig = (rigId, bones.ToArray());
        profile = null;
        ClearCues();
    }

    public bool Advance(string? loadedLayout, bool poseMode)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (string.IsNullOrWhiteSpace(loadedLayout))
        {
            Progress = MirrorSourceProgress.Layout;
            layoutLoaded = false;
            refreshProfile = true;
            return false;
        }
        layoutLoaded = true;
        bool rebound = source.RefreshBinding();
        if (observedLayout != loadedLayout || rebound)
        {
            observedLayout = loadedLayout;
            profile = null;
            ClearCues();
            vfxInstances.Clear();
            seedVfx = true;
        }
        if ((LivePublisher == null && sending is { IsCompleted: false }) || Fault != null) return false;
        long now = clock.GetTimestamp();
        if (LivePublisher != null)
        {
            long period = (long)(frameInterval.TotalSeconds * clock.TimestampFrequency);
            long due = nextLiveCaptureAt ?? now;
            if (now + clock.TimestampFrequency / 1000 < due) return false;
            nextLiveCaptureAt = now - due >= period ? now + period : due + period;
        }
        else
        {
            if (lastAttempt is { } previous && clock.GetElapsedTime(previous, now) < frameInterval) return false;
            lastAttempt = now;
        }

        if (profile?.LayoutId != loadedLayout || refreshProfile || clock.GetElapsedTime(profileReadAt, now) >= TimeSpan.FromSeconds(1))
        {
            Progress = MirrorSourceProgress.Appearance;
            if (!source.TryCaptureProfile(RoleId, loadedLayout, rig.Id, rig.Bones, out var refreshed)) return false;
            if (profile != null && !JsonElement.DeepEquals(profile.Appearance, refreshed.Appearance)) ClearCues();
            profile = refreshed with { EditableRoot = EditableRoot };
            refreshProfile = false;
            profileReadAt = now;
        }
        var snapshot = profile;
        Progress = MirrorSourceProgress.ActorState;
        if (!source.TryCaptureFrame(snapshot, poseMode, CaptureActiveVfx, out var frame,
            allowMissingAnimation: LivePublisher != null)) return false;
        Progress = MirrorSourceProgress.Publishing;
        var cueBatch = cues.ToArray();
        cues.Clear();
        if (LivePublisher == null) sending = Task.Run(() => SendAsync(snapshot, frame, cueBatch));
        else QueueLive(new(snapshot, frame with
        {
            SampleTimeMs = (long)clock.GetElapsedTime(0, now).TotalMilliseconds
        }, cueBatch));
        return true;
    }

    private void SetAnimationCue(ActorAnimationKeyframe frame, long now)
    {
        frame.Slot = Math.Min(frame.Slot, ActorAnimationSlots.MaxSlot);
        var channel = (frame.Slot, frame.Blend);
        bool start = frame.ActionTimelineId != 0;
        string? instance;
        if (start) animationInstances[channel] = instance = Guid.NewGuid().ToString("N");
        else if (!animationInstances.Remove(channel, out instance)) return;

        frame.Id = string.Empty;
        frame.Time = 0;
        frame.Speed = float.IsFinite(frame.Speed) ? Math.Clamp(frame.Speed, 0, 8) : 1;
        QueueCue(now, (revision, _) => AaaMirrorPayloads.AnimationCue(RoleId, revision, instance, frame, start));
    }

    private void OnAnimationDispatched(ActorAnimationKeyframe? frame)
    {
        if (!layoutLoaded || Fault != null) return;
        long now = clock.GetTimestamp();
        if (frame != null) SetAnimationCue(frame, now);
        else
            foreach (var (slot, blend) in animationInstances.Keys.ToArray())
                SetAnimationCue(new ActorAnimationKeyframe { Slot = slot, Blend = blend }, now);
    }

    private void OnVfxChanged(TimelineController.MirrorActorInput.VfxDispatch effect)
    {
        if ((effect.Started && !layoutLoaded) || Fault != null) return;
        AaaActiveVfx? mapped;
        if (effect.Started)
        {
            if (!AaaMirrorPayloads.IsVfxResource(effect.Path)) return;
            Guid? target = effect.TargetId is { } local ? source.ResolveSharedRole(local) : null;
            if (effect.TargetId.HasValue && target is null) return;
            mapped = new(effect.Instance, effect.DisplayId, effect.Path, target);
            if (!vfxInstances.TryAdd(effect.Instance, mapped)) return;
            hasVfxSnapshot = true;
        }
        else if (!vfxInstances.Remove(effect.Instance, out mapped)) return;

        QueueCue(clock.GetTimestamp(), (revision, stateSequence) =>
            AaaMirrorPayloads.VfxCue(RoleId, revision, mapped, effect.Started, stateSequence),
            retainUntilSent: !effect.Started);
    }

    private IReadOnlyList<AaaActiveVfx>? CaptureActiveVfx()
    {
        if (seedVfx)
        {
            seedVfx = false;
            source.ReadActiveVfx();
        }
        return hasVfxSnapshot ? vfxInstances.Values.ToArray() : null;
    }

    private void QueueCue(long now, Func<long, long, MirrorActorCue> create, bool retainUntilSent = false)
    {
        while (cues.TryPeek(out var pending) && !pending.RetainUntilSent && clock.GetElapsedTime(pending.CapturedAt, now) >= CueLifetime)
            cues.Dequeue();
        if (cues.Count == MaxPendingCues)
        {
            Volatile.Write(ref fault, new InvalidOperationException("The actor cannot keep up with local action and effect events."));
            return;
        }
        cues.Enqueue(new(now, create, retainUntilSent));
    }

    private void ClearCues()
    {
        animationInstances.Clear();
        cues.Clear();
    }

    private static MirrorActorFrame BoundSize(MirrorActorProfile snapshot, MirrorActorFrame frame) =>
        frame.Effects.TryGetProperty(nameof(AaaLiveEffects.ActiveVfx), out var effects) && effects.GetArrayLength() != 0 &&
        Encoding.UTF8.GetByteCount(MirrorActorPackets.Frame(frame, snapshot).GetRawText()) > MaxActorStateBytes
            ? AaaMirrorPayloads.WithoutActiveVfx(frame) : frame;

    private async Task SendAsync(MirrorActorProfile snapshot, MirrorActorFrame frame, PendingCue[] cueBatch)
    {
        try
        {
            frame = BoundSize(snapshot, frame);
            var receipt = await publisher.PublishAsync(snapshot, frame).ConfigureAwait(false);
            Volatile.Write(ref lastWrite, receipt);
            if (!receipt.Accepted) throw new InvalidOperationException(receipt.Reason);
            long deliveredFrame = receipt.DeliverySequence ?? receipt.Sequence;
            foreach (var cue in cueBatch)
            {
                double remaining = (cue.RetainUntilSent ? CueLifetime : CueLifetime - clock.GetElapsedTime(cue.CapturedAt)).TotalMilliseconds;
                if (remaining < MinimumRelayCueMilliseconds) continue;
                var written = await publisher.PublishCueAsync(RoleId, revision => cue.Create(revision, deliveredFrame),
                    (int)Math.Ceiling(remaining)).ConfigureAwait(false);
                if (!written.Accepted) throw new InvalidOperationException(written.Reason);
            }
        }
        catch (Exception error) { Volatile.Write(ref fault, error); }
    }

    public ValueTask DisposeAsync() => CloseAsync(true);

    internal async ValueTask CloseAsync(bool withdraw)
    {
        if (disposed) return;
        disposed = true;
        lock (liveGate) latest = null;
        source.AnimationDispatched -= OnAnimationDispatched;
        source.VfxChanged -= OnVfxChanged;
        ClearCues();
        vfxInstances.Clear();
        try { source.Dispose(); }
        finally
        {
            if (sending != null)
            {
                await sending.ConfigureAwait(false);
                if (withdraw && publisher.Fault == null)
                {
                    var receipt = await publisher.RemoveActorAsync(RoleId).ConfigureAwait(false);
                    if (!receipt.Accepted && Fault == null) throw new InvalidOperationException(receipt.Reason);
                }
            }
        }
    }
}
