namespace TimelineRecorder.Timeline;

// The editor matches these authored keys by stable ID and by time in their own track.
internal interface ITimedKeyframe
{
    string Id { get; set; }
    float Time { get; set; }
}
