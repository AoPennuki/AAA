using System;
using System.Collections.Generic;
using System.Numerics;

namespace TimelineRecorder.Timeline;

public sealed record TimelineParentClockRates(float? Root, float? Animation, float? Camera);

public sealed class TimelineKeyGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string? ParentId { get; set; }
    // Effective times and coordinates stay in the existing tracks for older readers.
    public float ParentTimeScale { get; set; } = 1;
    public float ParentTimeShift { get; set; }
    public TimelineParentClockRates? ParentClockRates { get; set; }
    public Vector3 ParentPositionOffset { get; set; }
    public uint Color { get; set; } = 0xFF55B9E8;
    public List<string> Members { get; set; } = new();

    public TimelineKeyGroup Clone() => new()
    {
        Id = Id,
        Name = Name,
        ParentId = ParentId,
        ParentTimeScale = ParentTimeScale,
        ParentTimeShift = ParentTimeShift,
        ParentClockRates = ParentClockRates,
        ParentPositionOffset = ParentPositionOffset,
        Color = Color,
        Members = new(Members),
    };
}
