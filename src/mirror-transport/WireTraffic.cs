using System.Diagnostics;

namespace TimelineRecorder.Mirror.V3;

internal readonly record struct WireTrafficSnapshot(long Sent, long Received, long SentBytes, long ReceivedBytes,
    double SerializeMilliseconds, double ParseMilliseconds, double? AckMilliseconds, double? AckAgeMilliseconds, long Duplicates);

internal sealed class WireTraffic
{
    private long sent, received, sentBytes, receivedBytes, serializeTicks, parseTicks, duplicates;
    private sealed record Ack(double Milliseconds, long At);
    private Ack? latestAck;

    internal void Sent(int bytes, long serialization)
    {
        Interlocked.Add(ref sentBytes, bytes);
        Interlocked.Add(ref serializeTicks, serialization);
        Interlocked.Increment(ref sent);
    }

    internal void Received(int bytes, long parsing)
    {
        Interlocked.Add(ref receivedBytes, bytes);
        Interlocked.Add(ref parseTicks, parsing);
        Interlocked.Increment(ref received);
    }

    internal void RecordAck(long start)
    {
        long now = Stopwatch.GetTimestamp();
        Volatile.Write(ref latestAck, new(Stopwatch.GetElapsedTime(start, now).TotalMilliseconds, now));
    }

    internal void Duplicate() => Interlocked.Increment(ref duplicates);

    internal WireTrafficSnapshot Read()
    {
        var ack = Volatile.Read(ref latestAck);
        return new(Interlocked.Read(ref sent), Interlocked.Read(ref received), Interlocked.Read(ref sentBytes),
            Interlocked.Read(ref receivedBytes),
            Stopwatch.GetElapsedTime(0, Interlocked.Read(ref serializeTicks)).TotalMilliseconds,
            Stopwatch.GetElapsedTime(0, Interlocked.Read(ref parseTicks)).TotalMilliseconds,
            ack?.Milliseconds, ack == null ? null : Stopwatch.GetElapsedTime(ack.At).TotalMilliseconds,
            Interlocked.Read(ref duplicates));
    }
}
