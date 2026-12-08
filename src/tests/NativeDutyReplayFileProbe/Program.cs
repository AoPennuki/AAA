using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using TimelineRecorder.Game;

const int header = NativeDutyReplayFile.HeaderSize + NativeDutyReplayFile.ChapterTableSize;
using var evidence = JsonDocument.Parse(File.ReadAllText(args[1]));
var entries = evidence.RootElement.GetProperty("files").EnumerateArray().ToArray();
int total = 0, splitHeader = 0, splitPayload = 0;
foreach (var entry in entries)
{
    string name = entry.GetProperty("file").GetString()!;
    string source = Path.Combine(args[0], name);
    var bytes = File.ReadAllBytes(source);
    Check(Convert.ToHexString(SHA256.HashData(bytes)).Equals(entry.GetProperty("sha256").GetString(),
        StringComparison.OrdinalIgnoreCase), "recorded SHA256");
    using var complete = NativeDutyReplayFile.Open(source);
    while (!complete.Complete) complete.ReadAvailable();
    Check(complete.Matches(bytes.AsSpan(0, 104)), "header match");
    var mismatchedHeader = bytes[..104];
    mismatchedHeader[20] ^= 0x80;
    Check(!complete.Matches(mismatchedHeader), "header mismatch");
    string staged = Path.Combine(args[2], Guid.NewGuid().ToString("N") + ".dat");
    try
    {
        using var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        output.Write(bytes.AsSpan(0, header));
        output.Flush();
        using var growing = NativeDutyReplayFile.Open(staged);
        int nextRead = 0, count = 0;
        unsafe
        {
            nint first = 0;
            Check(growing.GetReplayDataSegment(0) == null, "initial starvation");
            for (int i = header; i < bytes.Length;)
            {
                int write = Math.Min(4093, bytes.Length - i);
                output.Write(bytes.AsSpan(i, write));
                output.Flush();
                i += write;
                growing.ReadAvailable();
                if (first != 0) Check(first == (nint)growing.GetReplayDataSegment(0), "stable segment address");
                while (growing.GetReplayDataSegment(nextRead) is var segment && segment != null)
                {
                    if (first == 0) first = (nint)segment;
                    int length = 12 + BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(segment + 2, 2));
                    Check(new ReadOnlySpan<byte>(segment, length).SequenceEqual(
                        new ReadOnlySpan<byte>(complete.GetReplayDataSegment(nextRead), length)), "unaltered segment");
                    Check(growing.GetReplayDataSegment(nextRead + 1) == null, "unaligned original cursor");
                    nextRead += length;
                    count++;
                }
                if (i != bytes.Length)
                {
                    if (i - header - nextRead is > 0 and < 12) splitHeader++;
                    if (i - header - nextRead >= 12) splitPayload++;
                }
            }
        }
        Check(growing.Complete && nextRead == bytes.Length - header &&
            count == entry.GetProperty("segments").GetInt32(), "exact segment count and end");
        Console.WriteLine($"{name}: {count:N0} segments");
        total += count;
        output.SetLength(output.Length - 1);
        try { growing.ReadAvailable(); throw new Exception("Expected truncation rejection"); }
        catch (InvalidDataException) {}
    }
    finally { File.Delete(staged); }
}
Console.WriteLine($"PASS {entries.Length} replay inputs, {total:N0} segments, {splitHeader:N0} split headers, {splitPayload:N0} split bodies.");
static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
