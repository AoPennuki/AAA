#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.IO;

namespace TimelineRecorder.Game;

// FFXIVREPLAY v5, verified against the CN recordings and native playback loop.
internal sealed class NativeDutyReplayFile : IDisposable
{
    internal const int HeaderSize = 104;
    internal const int ChapterTableSize = 772;
    internal const int SegmentHeaderSize = 12;
    private const int ReadBudget = 256 * 1024;
    private const int MaxReplayBytes = 64 * 1024 * 1024;

    private readonly FileStream stream;
    private readonly byte[] header = new byte[HeaderSize + ChapterTableSize];
    private readonly byte[] data;
    private readonly BitArray segmentStarts;
    private int bytesRead;
    private int ready;
    private uint lastTime;

    internal int GameBuild { get; }
    internal int ReadyBytes => ready;
    internal int ReplayBytes => data.Length;
    internal bool Complete => ready == data.Length;

    private NativeDutyReplayFile(FileStream stream)
    {
        this.stream = stream;
        stream.ReadExactly(header);
        if (!header.AsSpan(0, 12).SequenceEqual("FFXIVREPLAY\0"u8) ||
            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(12)) != 5)
            throw new InvalidDataException("需要原生 FFXIVREPLAY v5 录像。");

        GameBuild = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16));
        int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(72));
        int chapters = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(HeaderSize));
        if (GameBuild <= 0 || size < SegmentHeaderSize || size > MaxReplayBytes ||
            chapters is < 0 or > 64 || stream.Length > header.Length + size)
            throw new InvalidDataException("录像头、章节数或声明长度无效。");

        data = GC.AllocateUninitializedArray<byte>(size, pinned: true);
        segmentStarts = new BitArray(size);
        for (int chapter = 0; chapter < chapters; chapter++)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(HeaderSize + 8 + chapter * 12));
            if (offset > size - SegmentHeaderSize)
                throw new InvalidDataException("录像章节超出声明的数据范围。");
        }
    }

    internal static NativeDutyReplayFile Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.SequentialScan);
        try { return new NativeDutyReplayFile(stream); }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // Native playback can rewrite local character metadata. Compare file/session
    // identity, duration and segment length without relying on the character ID.
    internal bool Matches(ReadOnlySpan<byte> nativeHeader) =>
        nativeHeader[..28].SequenceEqual(header.AsSpan(0, 28)) &&
        nativeHeader.Slice(32, 2).SequenceEqual(header.AsSpan(32, 2)) &&
        nativeHeader.Slice(72, 4).SequenceEqual(header.AsSpan(72, 4));

    internal void ReadAvailable()
    {
        long length = stream.Length;
        if (length < header.Length + bytesRead || length > header.Length + data.Length)
            throw new InvalidDataException("录像数据长度改变，增量读取需要只追加的数据源。");

        int count = (int)Math.Min(ReadBudget, length - header.Length - bytesRead);
        if (count == 0) return;
        bytesRead += stream.Read(data.AsSpan(bytesRead, count));

        while (bytesRead - ready >= SegmentHeaderSize)
        {
            var segment = data.AsSpan(ready, SegmentHeaderSize);
            int next = ready + SegmentHeaderSize + BinaryPrimitives.ReadUInt16LittleEndian(segment[2..]);
            if (next > data.Length)
                throw new InvalidDataException("录像段超出声明的数据范围。");
            if (next > bytesRead) break;

            uint time = BinaryPrimitives.ReadUInt32LittleEndian(segment[4..]);
            if (time < lastTime)
                throw new InvalidDataException("录像段时间倒退。");
            lastTime = time;
            segmentStarts[ready] = true;
            ready = next;
        }

        if (bytesRead == data.Length)
        {
            if (!Complete)
                throw new InvalidDataException("录像末尾有不完整的数据段。");
            int chapters = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(HeaderSize));
            for (int chapter = 0; chapter < chapters; chapter++)
            {
                int offset = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(HeaderSize + 8 + chapter * 12));
                if (!segmentStarts[offset])
                    throw new InvalidDataException("录像章节没有指向有效的段边界。");
            }
        }
    }

    internal unsafe byte* GetReplayDataSegment(long offset)
    {
        if (offset < 0 || offset >= ready || !segmentStarts[(int)offset]) return null;
        fixed (byte* start = data) return start + offset;
    }

    public void Dispose() => stream.Dispose();
}
