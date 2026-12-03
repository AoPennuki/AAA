namespace TimelineRecorder.Mirror.V3;

public interface IMirrorActorPublisher
{
    Exception? Fault { get; }
    long ReadActorControlEpoch(Guid role) => 0;
    bool MayPublishActor(Guid role) => true;
    Task<MirrorWriteResult> PublishAsync(MirrorActorProfile profile, MirrorActorFrame frame,
        CancellationToken cancellation = default);
    Task<MirrorWriteResult> PublishCueAsync(Guid role, Func<long, MirrorActorCue> createCue, int lifetimeMs,
        CancellationToken cancellation = default);
    Task<MirrorWriteResult> RemoveActorAsync(Guid role, CancellationToken cancellation = default);
}
