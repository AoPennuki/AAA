#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;

namespace TimelineRecorder.Timeline;

[Flags]
public enum BoneParameterChannels : byte
{
    Position = 1,
    Rotation = 2,
    Scale = 4,
    All = Position | Rotation | Scale,
}

public sealed class BoneParameterLogHeader
{
    public string Format { get; set; } = "AAA.BoneParameterLog";
    public int Version { get; set; } = 1;
    public string CoordinateSpace { get; set; } = "BoneLocal";
    public string PositionUnit { get; set; } = "GameUnit";
    public string RotationEncoding { get; set; } = "QuaternionXYZW";
    public string TimeUnit { get; set; } = "Seconds";
    public string DataPrecision { get; set; } = "Float32";
    public string SkeletonIdentity { get; set; } = string.Empty;
    public string TakePlacement { get; set; } = "Playhead";
    public double TimelineOffsetSeconds { get; set; }
    public ActorBinding Binding { get; set; } = new();
    public List<BoneParameterLogBone> Bones { get; set; } = new();
}

public sealed class BoneParameterLogBone
{
    public int Index { get; set; }
    public int NativeIndex { get; set; }
    public int DataOffsetFloat { get; set; }
    public ActorBoneId Bone { get; set; }
}

public sealed class BoneParameterLogFrame
{
    public ulong Sequence { get; set; }
    public double TimeSeconds { get; set; }
    public bool Checkpoint { get; set; }
    public List<BoneParameterLogChange> Changes { get; set; } = new();
}

public sealed class BoneParameterLogChange
{
    public int BoneIndex { get; set; }
    public BoneParameterChannels Channels { get; set; }
    public Vector3? Position { get; set; }
    public Quaternion? Rotation { get; set; }
    public Vector3? Scale { get; set; }
}

public sealed class BoneParameterLogData
{
    public BoneParameterLogHeader Header { get; set; } = new();
    public List<BoneParameterLogFrame> Frames { get; set; } = new();
    public int FrameCount { get; set; }
    public bool IsComplete { get; set; }
    public bool HasFooter { get; set; }
    internal string ArchiveSha256 { get; set; } = string.Empty;
    public bool HasTruncatedTail { get; set; }
    public bool HasSequenceGap { get; set; }
    public bool HasTimestampGap { get; set; }
    public int TimestampGapCount { get; set; }
    public double MaximumTimestampGapSeconds { get; set; }
    public ulong FirstSequence { get; set; }
    public ulong LastSequence { get; set; }
    public ulong MissingSequenceCount { get; set; }
}

internal sealed class BoneParameterLogTimestampTracker
{
    private const int WindowSize = 31;
    private const double GapRatio = 1.75;
    private const double MinimumGapSeconds = 0.1;
    private readonly double[] intervals = new double[WindowSize];
    private readonly double[] sortedIntervals = new double[WindowSize];
    private int intervalCount;
    private int nextIndex;
    private double previousTime;
    private bool hasPreviousTime;

    internal bool Observe(double time, out double interval)
    {
        interval = hasPreviousTime ? time - previousTime : 0;
        bool gap = intervalCount >= 2 && interval > Math.Max(MinimumGapSeconds,
            sortedIntervals[intervalCount / 2] * GapRatio);
        if (hasPreviousTime && interval > 0) AddInterval(interval);
        previousTime = time;
        hasPreviousTime = true;
        return gap;
    }

    private void AddInterval(double interval)
    {
        if (intervalCount == WindowSize)
        {
            double expired = intervals[nextIndex];
            int expiredIndex = LowerBound(expired);
            Array.Copy(sortedIntervals, expiredIndex + 1, sortedIntervals, expiredIndex, intervalCount - expiredIndex - 1);
            intervalCount--;
        }
        int insertIndex = LowerBound(interval);
        Array.Copy(sortedIntervals, insertIndex, sortedIntervals, insertIndex + 1, intervalCount - insertIndex);
        sortedIntervals[insertIndex] = interval;
        intervalCount++;
        intervals[nextIndex] = interval;
        nextIndex = (nextIndex + 1) % WindowSize;
    }

    private int LowerBound(double value)
    {
        int low = 0;
        int high = intervalCount;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (sortedIntervals[middle] < value) low = middle + 1;
            else high = middle;
        }
        return low;
    }
}

public readonly record struct BoneParameterLogConversionProgress(string Stage, int Percent);

public static class BoneParameterLogCodec
{
    private static readonly byte[] Magic = "AAABLOG1"u8.ToArray();
    private const byte FrameMarker = 0xA1;
    private const byte FooterMarker = 0xFF;
    private const int MaximumHeaderLength = 16 * 1024 * 1024;

    public static void Write(Stream stream, BoneParameterLogHeader header, IEnumerable<BoneParameterLogFrame> frames) =>
        Write(stream, header, frames, allowSequenceGaps: false);

    public static void Write(Stream stream, BoneParameterLogHeader header, IEnumerable<BoneParameterLogFrame> frames,
        bool allowSequenceGaps)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ValidateHeader(header);
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        WriteHeader(writer, header);

        ulong lastSequence = 0;
        double lastTime = -1;
        long count = 0;
        foreach (var frame in frames)
        {
            ValidateFrame(header, frame, lastSequence, lastTime, count == 0, allowSequenceGaps, out _);
            WriteFrame(writer, frame);
            lastSequence = frame.Sequence;
            lastTime = frame.TimeSeconds;
            count++;
        }

        WriteFooter(writer, count);
        writer.Flush();
    }

    public static BoneParameterLogData Read(Stream stream) => Read(stream, CancellationToken.None, null);

    public static BoneParameterLogHeader ReadHeader(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        byte[] magic = reader.ReadBytes(Magic.Length);
        if (!magic.AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Not an AAA bone parameter log.");
        int headerLength = reader.ReadInt32();
        if (headerLength <= 0 || headerLength > MaximumHeaderLength) throw new InvalidDataException("Invalid bone log header size.");
        byte[] headerBytes = reader.ReadBytes(headerLength);
        if (headerBytes.Length != headerLength) throw new EndOfStreamException("Incomplete bone log header.");
        var header = JsonSerializer.Deserialize<BoneParameterLogHeader>(headerBytes)
            ?? throw new InvalidDataException("Missing bone log header.");
        ValidateHeader(header);
        return header;
    }

    internal static BoneParameterLogHeader ReadHeaderWithFrameMarker(Stream stream)
    {
        var header = ReadHeader(stream);
        if (stream.ReadByte() != FrameMarker) throw new InvalidDataException("缓存中没有可恢复的帧记录。");
        return header;
    }

    private static BoneParameterLogData Read(Stream stream, CancellationToken cancellationToken,
        Action<double>? reportProgress)
    {
        ArgumentNullException.ThrowIfNull(stream);
        cancellationToken.ThrowIfCancellationRequested();
        var header = ReadHeader(stream);
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);

        var data = new BoneParameterLogData { Header = header };
        var timestampTracker = new BoneParameterLogTimestampTracker();
        ulong lastSequence = 0;
        double lastTime = -1;
        while (stream.Position < stream.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long recordStart = stream.Position;
            int marker = stream.ReadByte();
            if (marker < 0) break;
            if (marker == FooterMarker)
            {
                if (stream.Length - stream.Position < sizeof(long))
                {
                    data.HasTruncatedTail = true;
                    break;
                }
                long footerFrameCount = reader.ReadInt64();
                if (footerFrameCount != data.Frames.Count) throw new InvalidDataException("Bone log footer frame count does not match.");
                data.HasFooter = true;
                data.IsComplete = !data.HasSequenceGap && !data.HasTimestampGap && data.Frames.Count > 0 &&
                    data.FirstSequence == 0 && data.LastSequence == (ulong)data.Frames.Count - 1;
                if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected bytes after bone log footer.");
                break;
            }
            if (marker != FrameMarker) throw new InvalidDataException("Unknown bone log record.");
            try
            {
                var frame = ReadFrame(reader, header);
                uint checksum = reader.ReadUInt32();
                stream.Position = recordStart;
                byte[] payload = reader.ReadBytes(checked((int)(stream.Position - recordStart + FramePayloadLength(frame))));
                stream.Position = recordStart + payload.Length + sizeof(uint);
                if (Crc32(payload) != checksum) throw new InvalidDataException("Bone log frame checksum mismatch.");
                ValidateFrame(header, frame, lastSequence, lastTime, data.Frames.Count == 0,
                    allowSequenceGap: true, out bool sequenceGap);
                if (data.Frames.Count == 0) data.FirstSequence = frame.Sequence;
                if (sequenceGap)
                {
                    data.HasSequenceGap = true;
                    data.MissingSequenceCount += data.Frames.Count == 0
                        ? frame.Sequence
                        : frame.Sequence - lastSequence - 1;
                }
                bool timestampGap = timestampTracker.Observe(frame.TimeSeconds, out double sampleInterval);
                if (data.Frames.Count > 0)
                    data.MaximumTimestampGapSeconds = Math.Max(data.MaximumTimestampGapSeconds, sampleInterval);
                if (timestampGap)
                {
                    data.HasTimestampGap = true;
                    data.TimestampGapCount++;
                }
                data.Frames.Add(frame);
                data.FrameCount = data.Frames.Count;
                lastSequence = frame.Sequence;
                lastTime = frame.TimeSeconds;
                data.LastSequence = frame.Sequence;
                if ((data.Frames.Count & 0x3F) == 0 && stream.CanSeek && stream.Length > 0)
                    reportProgress?.Invoke(Math.Clamp((double)stream.Position / stream.Length, 0, 1));
            }
            catch (EndOfStreamException)
            {
                data.HasTruncatedTail = true;
                break;
            }
        }

        if (!data.HasFooter && !data.HasTruncatedTail && stream.Position == stream.Length)
            data.HasTruncatedTail = true;
        cancellationToken.ThrowIfCancellationRequested();
        reportProgress?.Invoke(1);
        return data;
    }

    public static ActorProjectFile ConvertToRenderedProject(BoneParameterLogData data) =>
        ConvertToRenderedProject(data, CancellationToken.None, null);

    private static ActorProjectFile ConvertToRenderedProject(BoneParameterLogData data,
        CancellationToken cancellationToken, Action<double>? reportProgress)
    {
        ValidateHeader(data.Header);
        if (data.Frames.Count == 0)
            throw new InvalidDataException("The parameter log has no complete frame to convert.");

        string takeId = Guid.NewGuid().ToString("N");
        var tracks = data.Header.Bones.ToDictionary(item => item.Index,
            item => new ActorBoneTrack { Bone = item.Bone, RenderedCapture = true, RenderedTakeId = takeId });
        var state = new ActorBoneAdjustment?[data.Header.Bones.Count];
        var lastChanged = new ulong[data.Header.Bones.Count, 3];
        var hasChanged = new bool[data.Header.Bones.Count, 3];
        for (int frameIndex = 0; frameIndex < data.Frames.Count; frameIndex++)
        {
            if ((frameIndex & 0x3F) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                reportProgress?.Invoke((double)frameIndex / data.Frames.Count);
            }
            var frame = data.Frames[frameIndex];
            float time = (float)(data.Header.TimelineOffsetSeconds + frame.TimeSeconds);
            if (!float.IsFinite(time)) throw new InvalidDataException("Bone log time exceeds the supported archive range.");
            foreach (var change in frame.Changes)
            {
                var previous = state[change.BoneIndex] ?? default;
                var position = change.Channels.HasFlag(BoneParameterChannels.Position) ? change.Position : previous.Position;
                var rotation = change.Channels.HasFlag(BoneParameterChannels.Rotation) ? change.Rotation : previous.Rotation;
                var scale = change.Channels.HasFlag(BoneParameterChannels.Scale) ? change.Scale : previous.Scale;
                state[change.BoneIndex] = new(position, rotation, scale);

                BoneParameterChannels changed = 0;
                if (change.Channels.HasFlag(BoneParameterChannels.Position) && previous.Position != position)
                    changed |= BoneParameterChannels.Position;
                if (change.Channels.HasFlag(BoneParameterChannels.Rotation) && previous.Rotation != rotation)
                    changed |= BoneParameterChannels.Rotation;
                if (change.Channels.HasFlag(BoneParameterChannels.Scale) && previous.Scale != scale)
                    changed |= BoneParameterChannels.Scale;
                if (changed == 0) continue;

                int boneIndex = change.BoneIndex;
                bool cut = false;
                for (int channel = 0; channel < 3; channel++)
                {
                    var flag = (BoneParameterChannels)(1 << channel);
                    if ((changed & flag) == 0) continue;
                    cut |= hasChanged[boneIndex, channel] && lastChanged[boneIndex, channel] + 1 < frame.Sequence;
                    hasChanged[boneIndex, channel] = true;
                    lastChanged[boneIndex, channel] = frame.Sequence;
                }

                tracks[boneIndex].Keyframes.Add(new(time,
                    new((changed & BoneParameterChannels.Position) != 0 ? position : null,
                        (changed & BoneParameterChannels.Rotation) != 0 ? rotation : null,
                        (changed & BoneParameterChannels.Scale) != 0 ? scale : null),
                    cut ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth));
            }
        }

        float takeStart = (float)(data.Header.TimelineOffsetSeconds + data.Frames[0].TimeSeconds);
        float takeEnd = (float)(data.Header.TimelineOffsetSeconds + data.Frames[^1].TimeSeconds);
        if (!float.IsFinite(takeStart) || !float.IsFinite(takeEnd) || takeEnd < takeStart)
            throw new InvalidDataException("Bone log Take range exceeds the supported archive time range.");
        var animation = new ActorAnimationTimeline
        {
            Binding = data.Header.Binding,
            RenderedBoneTakes = [new(takeId, takeStart, takeEnd)],
        };
        animation.BoneTracks = tracks.Values.Where(track => track.Keyframes.Count > 0)
            .OrderBy(track => track.Bone.Partial).ThenBy(track => track.Bone.Name, StringComparer.Ordinal).ToList();
        animation.Duration = TimelineMath.ActorAnimationDuration(animation);
        cancellationToken.ThrowIfCancellationRequested();
        reportProgress?.Invoke(1);
        return new ActorProjectFile
        {
            Actor = new SceneActorSlot
            {
                RoleLabel = data.Header.Binding.Name,
                SavedBindingMetadata = data.Header.Binding,
                BoneSkeletonIdentity = data.Header.SkeletonIdentity,
                AnimationTimeline = animation,
            },
        };
    }

    public static BoneParameterLogData ConvertToGarender(Stream source, string outputPath) =>
        ConvertToGarenderCore(source, outputPath, CancellationToken.None, null, retainDecodedFrames: true);

    public static BoneParameterLogData ConvertToGarender(Stream source, string outputPath, CancellationToken cancellationToken,
        Action<BoneParameterLogConversionProgress>? reportProgress)
        => ConvertToGarenderCore(source, outputPath, cancellationToken, reportProgress, retainDecodedFrames: true);

    internal static BoneParameterLogData ConvertToGarenderForBackground(Stream source, string outputPath,
        CancellationToken cancellationToken, Action<BoneParameterLogConversionProgress>? reportProgress) =>
        ConvertToGarenderCore(source, outputPath, cancellationToken, reportProgress, retainDecodedFrames: false);

    private static BoneParameterLogData ConvertToGarenderCore(Stream source, string outputPath,
        CancellationToken cancellationToken, Action<BoneParameterLogConversionProgress>? reportProgress, bool retainDecodedFrames)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        cancellationToken.ThrowIfCancellationRequested();
        reportProgress?.Invoke(new("读取缓存", 0));
        var data = Read(source, cancellationToken, fraction =>
            reportProgress?.Invoke(new("读取缓存", 5 + (int)Math.Round(fraction * 35))));
        if (data.Frames.Count == 0) throw new InvalidDataException("The source log has no complete frame to convert.");
        reportProgress?.Invoke(new("生成骨骼轨道", 40));
        var project = ConvertToRenderedProject(data, cancellationToken, fraction =>
            reportProgress?.Invoke(new("生成骨骼轨道", 40 + (int)Math.Round(fraction * 35))));
        if (!retainDecodedFrames) data.Frames.Clear();

        string fullOutputPath = Path.GetFullPath(outputPath);
        string outputDirectory = Path.GetDirectoryName(fullOutputPath)!;
        Directory.CreateDirectory(outputDirectory);
        string temporaryPath = Path.Combine(outputDirectory,
            $".{Path.GetFileName(fullOutputPath)}.{Guid.NewGuid():N}.converting");
        bool complete = data.IsComplete && !data.HasTruncatedTail && !data.HasSequenceGap && !data.HasTimestampGap;
        if (!complete && File.Exists(fullOutputPath))
            throw new IOException("恢复片段只能保存到新文件，请保留已有存档并选择新的文件名。");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using (var staging = BoneCaptureFiles.CreateTemporaryArchive(temporaryPath))
            {
                reportProgress?.Invoke(new("写入临时存档", 75));
                TimelineIo.SaveActorProject(staging, project);
                staging.Flush(flushToDisk: true);
                cancellationToken.ThrowIfCancellationRequested();
                reportProgress?.Invoke(new("验证临时存档", 90));
                staging.Position = 0;
                var restored = TimelineIo.LoadActorProject(staging, out string sha256);
                var expected = project.Actor.AnimationTimeline.BoneTracks;
                var actual = restored.Actor.AnimationTimeline.BoneTracks;
                if (!SameTracks(expected, actual, cancellationToken) ||
                    !restored.Actor.AnimationTimeline.RenderedBoneTakes.SequenceEqual(project.Actor.AnimationTimeline.RenderedBoneTakes) ||
                    restored.Actor.BoneSkeletonIdentity != project.Actor.BoneSkeletonIdentity)
                    throw new InvalidDataException("The generated archive did not preserve the converted bone samples and skeleton identity.");
                cancellationToken.ThrowIfCancellationRequested();
                data.ArchiveSha256 = sha256;
                if (OperatingSystem.IsWindows()) BoneCaptureFiles.SetDeleteOnClose(staging.SafeFileHandle, false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (complete && File.Exists(fullOutputPath)) File.Replace(temporaryPath, fullOutputPath, null);
            else File.Move(temporaryPath, fullOutputPath);
            reportProgress?.Invoke(new("转换并验证完成", 100));
            return data;
        }
        finally { TryDelete(temporaryPath); }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool SameTracks(IReadOnlyList<ActorBoneTrack> expected, IReadOnlyList<ActorBoneTrack> actual,
        CancellationToken cancellationToken = default)
    {
        if (expected.Count != actual.Count) return false;
        for (int i = 0; i < expected.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var left = expected[i];
            var right = actual[i];
            if (left.Bone != right.Bone || left.RenderedTakeId != right.RenderedTakeId || !right.RenderedCapture ||
                left.Keyframes.Count != right.Keyframes.Count) return false;
            for (int key = 0; key < left.Keyframes.Count; key++)
            {
                if ((key & 0x3FF) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (left.Keyframes[key].Time != right.Keyframes[key].Time || left.Keyframes[key].Value != right.Keyframes[key].Value ||
                    left.Keyframes[key].Interpolation != right.Keyframes[key].Interpolation) return false;
            }
        }
        return true;
    }

    internal static void ValidateHeader(BoneParameterLogHeader header)
    {
        if (header.Format != "AAA.BoneParameterLog" || header.Version != 1 || header.CoordinateSpace != "BoneLocal" ||
            header.PositionUnit != "GameUnit" || header.RotationEncoding != "QuaternionXYZW" || header.TimeUnit != "Seconds" ||
            header.DataPrecision != "Float32" || header.TakePlacement is not ("Playhead" or "Append") ||
            !double.IsFinite(header.TimelineOffsetSeconds) || header.TimelineOffsetSeconds < 0 ||
            header.Binding == null || header.Bones == null || header.Bones.Count == 0 || header.Bones.Count > ushort.MaxValue)
            throw new InvalidDataException("Unsupported or incomplete bone parameter log header.");
        var indexes = new HashSet<int>();
        var nativeIndexes = new HashSet<(int Partial, int Index)>();
        var boneIds = new HashSet<ActorBoneId>();
        foreach (var bone in header.Bones)
            if (bone == null || bone.Index < 0 || bone.Index >= header.Bones.Count || !indexes.Add(bone.Index) ||
                bone.NativeIndex < 0 || !nativeIndexes.Add((bone.Bone.Partial, bone.NativeIndex)) ||
                !boneIds.Add(bone.Bone) || bone.DataOffsetFloat != bone.Index * 10 ||
                string.IsNullOrWhiteSpace(bone.Bone.Name) || bone.Bone.Partial < 0 || !Enum.IsDefined(bone.Bone.Slot))
                throw new InvalidDataException("Invalid or non-contiguous bone index map.");
        string identity = ComputeSkeletonIdentity(header.Bones);
        if (string.IsNullOrEmpty(header.SkeletonIdentity)) header.SkeletonIdentity = identity;
        else if (!string.Equals(header.SkeletonIdentity, identity, StringComparison.Ordinal))
            throw new InvalidDataException("Bone log skeleton identity does not match its index map.");
    }

    internal static string ComputeSkeletonIdentity(IReadOnlyList<BoneParameterLogBone> bones)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            foreach (var bone in bones.OrderBy(item => item.Index))
            {
                writer.Write(bone.Index);
                writer.Write(bone.NativeIndex);
                writer.Write(bone.Bone.Partial);
                writer.Write((int)bone.Bone.Slot);
                writer.Write(bone.Bone.Name);
            }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    internal static void WriteHeader(BinaryWriter writer, BoneParameterLogHeader header)
    {
        ValidateHeader(header);
        byte[] headerBytes = JsonSerializer.SerializeToUtf8Bytes(header);
        writer.Write(Magic);
        writer.Write(headerBytes.Length);
        writer.Write(headerBytes);
    }

    internal static void WriteFrame(BinaryWriter writer, BoneParameterLogFrame frame)
    {
        byte[] payload = SerializeFrame(frame);
        writer.Write(payload);
        writer.Write(Crc32(payload));
    }

    internal static void WriteFooter(BinaryWriter writer, long frameCount)
    {
        writer.Write(FooterMarker);
        writer.Write(frameCount);
    }

    private static void ValidateFrame(BoneParameterLogHeader header, BoneParameterLogFrame frame,
        ulong previousSequence, double previousTime, bool first, bool allowSequenceGap, out bool sequenceGap)
    {
        sequenceGap = false;
        if (frame == null || !double.IsFinite(frame.TimeSeconds) || frame.TimeSeconds < 0 ||
            (!first && (frame.Sequence <= previousSequence || frame.TimeSeconds <= previousTime)) ||
            frame.Changes == null || frame.Changes.Count > header.Bones.Count)
            throw new InvalidDataException("Invalid bone parameter log frame.");
        if (first && frame.Sequence != 0)
        {
            if (!allowSequenceGap) throw new InvalidDataException("The first bone log frame must start at sequence zero.");
            sequenceGap = true;
        }
        else if (!first && frame.Sequence != previousSequence + 1)
        {
            if (!allowSequenceGap) throw new InvalidDataException("Bone log sequence contains a gap.");
            sequenceGap = true;
        }
        if (first && (!frame.Checkpoint || frame.Changes.Count != header.Bones.Count))
            throw new InvalidDataException("The first bone log frame must be a complete checkpoint.");
        var indexes = new HashSet<int>();
        foreach (var change in frame.Changes)
        {
            if (change == null || change.BoneIndex < 0 || change.BoneIndex >= header.Bones.Count || !indexes.Add(change.BoneIndex) ||
                change.Channels == 0 || (change.Channels & ~BoneParameterChannels.All) != 0 ||
                change.Channels.HasFlag(BoneParameterChannels.Position) != change.Position.HasValue ||
                change.Channels.HasFlag(BoneParameterChannels.Rotation) != change.Rotation.HasValue ||
                change.Channels.HasFlag(BoneParameterChannels.Scale) != change.Scale.HasValue)
                throw new InvalidDataException("Invalid bone parameter change.");
            if (frame.Checkpoint && change.Channels != BoneParameterChannels.All)
                throw new InvalidDataException("A checkpoint must contain complete P/R/S for every mapped bone.");
            _ = new ActorBoneAdjustment(change.Position, change.Rotation, change.Scale).Normalize();
        }
        if (frame.Checkpoint && frame.Changes.Count != header.Bones.Count)
            throw new InvalidDataException("A checkpoint must contain every mapped bone.");
    }

    private static byte[] SerializeFrame(BoneParameterLogFrame frame)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(FrameMarker);
        writer.Write(frame.Sequence);
        writer.Write(frame.TimeSeconds);
        writer.Write(frame.Checkpoint);
        writer.Write((ushort)frame.Changes.Count);
        foreach (var change in frame.Changes)
        {
            writer.Write((ushort)change.BoneIndex);
            writer.Write((byte)change.Channels);
            if (change.Position is { } position) Write(writer, position);
            if (change.Rotation is { } rotation) Write(writer, rotation);
            if (change.Scale is { } scale) Write(writer, scale);
        }
        writer.Flush();
        return stream.ToArray();
    }

    private static BoneParameterLogFrame ReadFrame(BinaryReader reader, BoneParameterLogHeader header)
    {
        var frame = new BoneParameterLogFrame
        {
            Sequence = reader.ReadUInt64(),
            TimeSeconds = reader.ReadDouble(),
            Checkpoint = reader.ReadBoolean(),
        };
        int count = reader.ReadUInt16();
        if (count > header.Bones.Count) throw new InvalidDataException("Bone log frame has too many changes.");
        for (int i = 0; i < count; i++)
        {
            int bone = reader.ReadUInt16();
            var channels = (BoneParameterChannels)reader.ReadByte();
            frame.Changes.Add(new()
            {
                BoneIndex = bone,
                Channels = channels,
                Position = channels.HasFlag(BoneParameterChannels.Position) ? ReadVector3(reader) : null,
                Rotation = channels.HasFlag(BoneParameterChannels.Rotation) ? ReadQuaternion(reader) : null,
                Scale = channels.HasFlag(BoneParameterChannels.Scale) ? ReadVector3(reader) : null,
            });
        }
        return frame;
    }

    private static int FramePayloadLength(BoneParameterLogFrame frame) =>
        1 + sizeof(ulong) + sizeof(double) + sizeof(bool) + sizeof(ushort) + frame.Changes.Sum(change =>
            sizeof(ushort) + sizeof(byte) + (change.Position.HasValue ? 3 * sizeof(float) : 0) +
            (change.Rotation.HasValue ? 4 * sizeof(float) : 0) + (change.Scale.HasValue ? 3 * sizeof(float) : 0));

    private static void Write(BinaryWriter writer, Vector3 value)
    {
        writer.Write(value.X); writer.Write(value.Y); writer.Write(value.Z);
    }

    private static void Write(BinaryWriter writer, Quaternion value)
    {
        writer.Write(value.X); writer.Write(value.Y); writer.Write(value.Z); writer.Write(value.W);
    }

    private static Vector3 ReadVector3(BinaryReader reader) => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
    private static Quaternion ReadQuaternion(BinaryReader reader) => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }
}

public sealed class BoneParameterLogWriter : IAsyncDisposable
{
    private const int QueueCapacity = 131072;
    private const ulong CheckpointInterval = 120;

    private readonly object gate = new();
    private readonly object producerGate = new();
    private readonly BoneParameterLogRecord[] queue;
    private readonly BoneParameterLogRecord[] pendingChanges;
    private readonly ActorBoneAdjustment[] currentPose;
    private readonly ActorBoneAdjustment[] lastWrittenPose;
    private readonly BoneParameterChannels[] currentChannels;
    private readonly bool[] hasLastWrittenPose;
    private readonly BoneParameterLogTimestampTracker timestampTracker = new();
    private readonly Stream stream;
    private readonly BinaryWriter binaryWriter;
    private readonly AutoResetEvent queueChanged = new(false);
    private readonly ManualResetEventSlim? writerStartGate;
    private readonly Task writerTask;
    private int readIndex, writeIndex, queued;
    private bool stopping, completeRequested, disposed;
    private string failure = string.Empty;
    private ulong previousSequence;
    private double previousTime = -1;
    private long writtenFrames;
    private long timestampGapCount;
    private double maximumSampleGapSeconds;

    public string Path { get; }
    public string Failure { get { lock (gate) return failure; } }
    public long WrittenFrames => Interlocked.Read(ref writtenFrames);
    public long TimestampGapCount => Interlocked.Read(ref timestampGapCount);
    public double MaximumSampleGapSeconds => Volatile.Read(ref maximumSampleGapSeconds);
    public int BoneCount => lastWrittenPose.Length;
    public IReadOnlyList<BoneParameterLogBone> BoneMap { get; }

    public BoneParameterLogWriter(string path, BoneParameterLogHeader header)
        : this(path, header, QueueCapacity)
    {
    }

    internal BoneParameterLogWriter(string path, BoneParameterLogHeader header, int queueCapacity)
        : this(path, header, queueCapacity, writerStartGate: null)
    {
    }

    internal BoneParameterLogWriter(string path, BoneParameterLogHeader header, int queueCapacity,
        ManualResetEventSlim? writerStartGate)
        : this(path, header, queueCapacity, writerStartGate, outputStream: null)
    {
    }

    internal BoneParameterLogWriter(string path, BoneParameterLogHeader header, int queueCapacity,
        ManualResetEventSlim? writerStartGate, Stream? outputStream)
    {
        if (queueCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        BoneParameterLogCodec.ValidateHeader(header);
        Path = System.IO.Path.GetFullPath(path);
        if (outputStream == null) Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        queue = new BoneParameterLogRecord[queueCapacity];
        this.writerStartGate = writerStartGate;
        stream = outputStream ?? new FileStream(Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
            64 * 1024, FileOptions.SequentialScan);
        binaryWriter = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        try
        {
            BoneParameterLogCodec.WriteHeader(binaryWriter, header);
            binaryWriter.Flush();
            BoneMap = header.Bones.OrderBy(bone => bone.Index).ToArray();
            lastWrittenPose = new ActorBoneAdjustment[header.Bones.Count];
            currentPose = new ActorBoneAdjustment[header.Bones.Count];
            currentChannels = new BoneParameterChannels[header.Bones.Count];
            hasLastWrittenPose = new bool[header.Bones.Count];
            pendingChanges = new BoneParameterLogRecord[header.Bones.Count];
            writerTask = Task.Run(WriterLoop);
        }
        catch
        {
            binaryWriter.Dispose();
            stream.Dispose();
            throw;
        }
    }

    public bool TryAppendSample(ulong sequence, double timeSeconds, ReadOnlySpan<ActorBoneAdjustment> pose)
    {
        if (pose.Length != lastWrittenPose.Length || !double.IsFinite(timeSeconds) || timeSeconds < 0) return Fail("采样结构或时间戳无效。");
        lock (producerGate)
        {
            lock (gate)
                if (disposed || stopping || failure.Length != 0) return false;

            if (sequence <= previousSequence && hasLastWrittenPose[0] || timeSeconds <= previousTime && hasLastWrittenPose[0])
                return Fail("采样序号或时间戳不递增。");
            bool timestampGap = timestampTracker.Observe(timeSeconds, out double sampleGap);
            if (hasLastWrittenPose[0])
                Volatile.Write(ref maximumSampleGapSeconds, Math.Max(maximumSampleGapSeconds, sampleGap));
            if (timestampGap) Interlocked.Increment(ref timestampGapCount);

            bool checkpoint = !hasLastWrittenPose[0] || sequence % CheckpointInterval == 0;
            int changeCount = 0;
            for (int i = 0; i < pose.Length; i++)
            {
                var value = pose[i];
                try { value = value.Normalize(); }
                catch (InvalidDataException) { return Fail($"骨骼索引 {i} 的 P/R/S 非有限或无效。"); }
                if (value.Position == null || value.Rotation == null || value.Scale == null)
                    return Fail($"骨骼索引 {i} 未提供完整 P/R/S。");
                currentPose[i] = value;

                var channels = checkpoint ? BoneParameterChannels.All : ChangedChannels(lastWrittenPose[i], value);
                currentChannels[i] = channels;
                if (channels == 0) continue;
                pendingChanges[changeCount++] = new(sequence, timeSeconds, i, channels, value, false, false, 0);
            }

            lock (gate)
            {
                if (disposed || stopping || failure.Length != 0) return false;
                if (queued + changeCount + 1 > queue.Length)
                    return FailLocked("原始参数日志缓冲区溢出，已停止采集并保留当前缓存。");

                queue[writeIndex] = BoneParameterLogRecord.Frame(sequence, timeSeconds, checkpoint, changeCount);
                writeIndex = (writeIndex + 1) % queue.Length;
                queued++;
                for (int i = 0; i < changeCount; i++)
                {
                    queue[writeIndex] = pendingChanges[i];
                    writeIndex = (writeIndex + 1) % queue.Length;
                    queued++;
                }
                queueChanged.Set();
            }

            for (int i = 0; i < pose.Length; i++)
            {
                var written = lastWrittenPose[i];
                var channels = currentChannels[i];
                if ((channels & BoneParameterChannels.Position) != 0)
                    written = written with { Position = currentPose[i].Position };
                if ((channels & BoneParameterChannels.Rotation) != 0)
                    written = written with { Rotation = currentPose[i].Rotation };
                if ((channels & BoneParameterChannels.Scale) != 0)
                    written = written with { Scale = currentPose[i].Scale };
                lastWrittenPose[i] = written;
                hasLastWrittenPose[i] = true;
            }
            previousSequence = sequence;
            previousTime = timeSeconds;
            return true;
        }
    }

    public Task CompleteAsync()
    {
        lock (gate)
        {
            if (!stopping)
            {
                completeRequested = true;
                stopping = true;
                queueChanged.Set();
            }
        }
        return FinishAsync();
    }

    public Task AbortAsync()
    {
        lock (gate)
        {
            if (!stopping)
            {
                stopping = true;
                queueChanged.Set();
            }
        }
        return FinishAsync();
    }

    private async Task FinishAsync()
    {
        await writerTask.ConfigureAwait(false);
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            binaryWriter.Dispose();
            stream.Dispose();
            queueChanged.Dispose();
        }
        if (failure.Length != 0) throw new IOException(failure);
    }

    private void WriterLoop()
    {
        writerStartGate?.Wait();
        var drainedRecords = new BoneParameterLogRecord[lastWrittenPose.Length + 1];
        while (true)
        {
            int drainedRecordCount = 0;
            bool corruptQueue = false;
            bool finish;
            lock (gate)
            {
                if (queued > 0)
                {
                    var marker = queue[readIndex];
                    if (!marker.IsFrame)
                    {
                        FailLocked("日志队列帧结构损坏。");
                        corruptQueue = true;
                    }
                    if (!corruptQueue && queued >= marker.ChangeCount + 1)
                    {
                        drainedRecords[drainedRecordCount++] = marker;
                        readIndex = (readIndex + 1) % queue.Length;
                        queued--;
                        for (int i = 0; i < marker.ChangeCount; i++)
                        {
                            drainedRecords[drainedRecordCount++] = queue[readIndex];
                            readIndex = (readIndex + 1) % queue.Length;
                            queued--;
                        }
                    }
                }
                finish = stopping && queued == 0;
            }

            if (corruptQueue) break;
            if (drainedRecordCount != 0)
            {
                try
                {
                    var marker = drainedRecords[0];
                    var frame = new BoneParameterLogFrame
                    {
                        Sequence = marker.Sequence,
                        TimeSeconds = marker.TimeSeconds,
                        Checkpoint = marker.Checkpoint,
                        Changes = new List<BoneParameterLogChange>(marker.ChangeCount),
                    };
                    for (int i = 1; i < drainedRecordCount; i++)
                    {
                        var change = drainedRecords[i];
                        frame.Changes.Add(new BoneParameterLogChange
                        {
                            BoneIndex = change.BoneIndex,
                            Channels = change.Channels,
                            Position = change.Channels.HasFlag(BoneParameterChannels.Position) ? change.Value.Position : null,
                            Rotation = change.Channels.HasFlag(BoneParameterChannels.Rotation) ? change.Value.Rotation : null,
                            Scale = change.Channels.HasFlag(BoneParameterChannels.Scale) ? change.Value.Scale : null,
                        });
                    }
                    BoneParameterLogCodec.WriteFrame(binaryWriter, frame);
                    Interlocked.Increment(ref writtenFrames);
                    if ((writtenFrames & 31) == 0) binaryWriter.Flush();
                }
                catch (Exception ex)
                {
                    lock (gate) FailLocked("日志后台写入失败，缓存已保留：" + ex.Message);
                    break;
                }
                continue;
            }
            if (finish) break;
            queueChanged.WaitOne(50);
        }

        lock (gate)
        {
            if (failure.Length == 0 && completeRequested && queued == 0)
            {
                try
                {
                    BoneParameterLogCodec.WriteFooter(binaryWriter, WrittenFrames);
                    binaryWriter.Flush();
                    if (stream is FileStream fileStream) fileStream.Flush(flushToDisk: true);
                    else stream.Flush();
                }
                catch (Exception ex) { FailLocked("日志完成标记写入失败，缓存已保留：" + ex.Message); }
            }
        }
    }

    private bool Fail(string reason)
    {
        lock (gate) return FailLocked(reason);
    }

    private bool FailLocked(string reason)
    {
        if (failure.Length == 0) failure = reason;
        stopping = true;
        completeRequested = false;
        queueChanged.Set();
        return false;
    }

    private static BoneParameterChannels ChangedChannels(ActorBoneAdjustment previous, ActorBoneAdjustment current)
    {
        BoneParameterChannels channels = 0;
        if (previous.Position != current.Position) channels |= BoneParameterChannels.Position;
        var left = previous.Rotation!.Value;
        var right = current.Rotation!.Value;
        // Compare against the last persisted quaternion. Normalize the sign
        // first so q and -q represent the same rotation, then retain even
        // sub-milliradian changes instead of accumulating them until a checkpoint.
        if (Quaternion.Dot(left, right) < 0) right = new(-right.X, -right.Y, -right.Z, -right.W);
        if (MathF.Abs(left.X - right.X) > 1e-7f || MathF.Abs(left.Y - right.Y) > 1e-7f ||
            MathF.Abs(left.Z - right.Z) > 1e-7f || MathF.Abs(left.W - right.W) > 1e-7f)
            channels |= BoneParameterChannels.Rotation;
        if (previous.Scale != current.Scale) channels |= BoneParameterChannels.Scale;
        return channels;
    }

    public ValueTask DisposeAsync() => new(AbortAsync());

    private readonly record struct BoneParameterLogRecord(ulong Sequence, double TimeSeconds, int BoneIndex,
        BoneParameterChannels Channels, ActorBoneAdjustment Value, bool IsFrame, bool Checkpoint, ushort ChangeCount)
    {
        internal static BoneParameterLogRecord Frame(ulong sequence, double time, bool checkpoint, int count) =>
            new(sequence, time, -1, 0, default, true, checkpoint, checked((ushort)count));
    }
}
