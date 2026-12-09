using System.Numerics;

namespace TimelineRecorder.Timeline;

public enum ActorRenderedGazeJoint : byte
{
    LowerSpine, MiddleSpine, UpperSpine, Head, LeftEye, RightEye,
}

public readonly record struct ActorRenderedGaze(ActorRenderedGazeJoint Joint, Quaternion Rotation)
{
    internal static ActorGazeChannel ChannelFor(ActorRenderedGazeJoint joint) => joint switch
    {
        ActorRenderedGazeJoint.Head => ActorGazeChannel.Head,
        ActorRenderedGazeJoint.LeftEye or ActorRenderedGazeJoint.RightEye => ActorGazeChannel.Eyes,
        _ => ActorGazeChannel.Torso
    };

    internal static uint ChannelMask(ActorRenderedGazeJoint joint) => 1u << (int)ChannelFor(joint);

    internal static string BoneName(ActorRenderedGazeJoint joint) => joint switch
    {
        ActorRenderedGazeJoint.LowerSpine => "j_sebo_a",
        ActorRenderedGazeJoint.MiddleSpine => "j_sebo_b",
        ActorRenderedGazeJoint.UpperSpine => "j_sebo_c",
        ActorRenderedGazeJoint.Head => "j_kao",
        ActorRenderedGazeJoint.LeftEye => "j_f_eye_l",
        ActorRenderedGazeJoint.RightEye => "j_f_eye_r",
        _ => throw new System.ArgumentOutOfRangeException(nameof(joint))
    };
}
