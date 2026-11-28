using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace TimelineRecorder.Game.Camera.NativeControl;

internal static class AaaCameraTrace
{
    private const int Capacity = 4096;
    private static readonly object Gate = new();
    private static readonly Sample[] Samples = new Sample[Capacity];
    private static long count;
    private static bool enabled;

    internal static bool Enabled => Volatile.Read(ref enabled);

    internal enum Stage { Framework, UiDraw, Route, Input, Publish, Apply }
    private readonly record struct Sample(long Ticks, Stage Stage, long Id, float A, float B, float C, float D);

    internal static void Start()
    {
        lock (Gate)
        {
            count = 0;
            Volatile.Write(ref enabled, true);
        }
    }

    internal static void Record(Stage stage, long id = 0, float a = 0, float b = 0, float c = 0, float d = 0)
    {
        if (!Enabled) return;
        var sample = new Sample(Stopwatch.GetTimestamp(), stage, id, a, b, c, d);
        lock (Gate)
        {
            if (enabled) Samples[count++ % Capacity] = sample;
        }
    }

    internal static int Stop(string path)
    {
        Sample[] capture;
        lock (Gate)
        {
            Volatile.Write(ref enabled, false);
            capture = new Sample[Math.Min(count, Capacity)];
            long first = count - capture.Length;
            for (int i = 0; i < capture.Length; i++)
                capture[i] = Samples[(first + i) % Capacity];
        }
        using var writer = File.CreateText(path);
        writer.WriteLine($"stopwatch_hz,{Stopwatch.Frequency}");
        writer.WriteLine("ticks,stage,id,a,b,c,d");
        foreach (var s in capture)
            writer.WriteLine(FormattableString.Invariant($"{s.Ticks},{s.Stage},{s.Id},{s.A:R},{s.B:R},{s.C:R},{s.D:R}"));
        return capture.Length;
    }
}
