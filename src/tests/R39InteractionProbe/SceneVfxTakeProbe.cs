using System.Numerics;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class SceneVfxTakeProbe
{
    internal static void Verify()
    {
        var take = new SceneVfxTake(2, false);
        var ambient = Sample(1, 1, 1, null);
        var placement = Sample(2, 2, 4, null);
        var moving = Sample(1, 3, 8, 40);
        var shortEffect = Sample(5, 2, 16, 70);
        take.Observe(new(1, [ambient], [], []));

        take.Time = 2.10f;
        take.Observe(new(1, [ambient, placement], [moving], [new(shortEffect, 34)]));
        take.Time = 2.15f;
        take.Observe(new(1, null, [moving with { Position = new(9, 0, 0), AgeMs = 90 }], [new(shortEffect, 34)]));
        take.Time = 2.25f;
        take.Observe(new(1, [ambient], [], []));
        var clips = take.Finish();

        Check(clips.Length == 3 && clips.All(clip => clip.Kind == SceneObjectKind.StaticVfx &&
            clip.Cues.Count == 2 && clip.Cues[0].Start && !clip.Cues[1].Start), "independent placement, movement, and pulse clips");
        var movement = clips.Single(clip => clip.Initial.Value.Position.X == 8);
        Check(movement.Keys.Single().Value.Position.X == 9 && Near(movement.Cues[0].Time, 2.06f) &&
            Near(movement.Cues[1].Time, 2.25f), "pose and measured start/stop");
        var placed = clips.Single(clip => clip.Initial.Value.Position.X == 4);
        Check(Near(placed.Cues[1].Time, 2.25f), "unavailable layout observation does not end active VFX");
        var pulse = clips.Single(clip => clip.Initial.Value.Position.X == 16);
        Check(Near(pulse.Cues[1].Time - pulse.Cues[0].Time, .034f), "short pulse retained exactly once");
        Console.WriteLine("PASS scene VFX take: native placement, scheduler transforms, one-shot duration, unavailable observation");
    }

    private static AaaDutyVfx Sample(ulong id, uint generation, float x, int? age) =>
        new(id, generation, "vfx/common/eff/gl_snow.avfx", new(x, 0, 0),
            Quaternion.Identity, Vector3.One, 1, Vector4.One) { AgeMs = age };

    private static bool Near(float actual, float expected) => Math.Abs(actual - expected) < .0001f;
    private static void Check(bool passed, string description)
    {
        if (!passed) throw new InvalidOperationException(description);
    }
}
