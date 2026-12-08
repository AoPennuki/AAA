#nullable enable
using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using NAudio;
using NAudio.Dmo;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace TimelineRecorder.Game;

internal readonly record struct WaveformPeak(float Minimum, float Maximum);

internal static class ReferenceAudioInput
{
    private sealed class WaveFormatView(WaveFileReader reader, WaveFormat format) : IWaveProvider
    {
        public WaveFormat WaveFormat => format;
        public int Read(byte[] buffer, int offset, int count) => reader.Read(buffer, offset, count);
    }

    internal static WaveStream Open(string path, out ISampleProvider samples)
    {
        if (Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            var reader = new WaveFileReader(path);
            try
            {
                // Extensible PCM/float still contains ordinary interleaved samples.
                // Disambiguate the subtype before choosing the managed converter.
                var format = GetSampleFormat(reader.WaveFormat);
                if (format.Encoding is WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat)
                {
                    samples = new WaveFormatView(reader, format).ToSampleProvider();
                    return reader;
                }
            }
            catch
            {
                reader.Dispose();
                throw;
            }
            reader.Dispose();
        }
        var decoded = new AudioFileReader(path);
        samples = decoded;
        return decoded;
    }

    private static WaveFormat GetSampleFormat(WaveFormat format)
    {
        if (format is WaveFormatExtensible extensible) return extensible.ToStandardWaveFormat();

        // NAudio 2.2.1 reads the on-disk extensible header as WaveFormatExtraData.
        if (format is not WaveFormatExtraData { Encoding: WaveFormatEncoding.Extensible, ExtraSize: >= 22 } extra)
            return format;

        var subtype = new Guid(extra.ExtraData.AsSpan(6, 16));
        if (subtype == AudioMediaSubtypes.MEDIASUBTYPE_PCM)
            return new WaveFormat(format.SampleRate, format.BitsPerSample, format.Channels);
        if (subtype == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT && format.BitsPerSample == 32)
            return WaveFormat.CreateIeeeFloatWaveFormat(format.SampleRate, format.Channels);
        return format;
    }
}

internal readonly record struct ReferenceAudioFileVersion(long Length, DateTime CreatedUtc, DateTime WrittenUtc)
{
    internal static ReferenceAudioFileVersion Read(FileStream file) =>
        new(file.Length, File.GetCreationTimeUtc(file.SafeFileHandle), File.GetLastWriteTimeUtc(file.SafeFileHandle));
}

internal sealed record ReferenceAudioClip(string FilePath, float Duration, WaveformPeak[] Peaks,
    string ContentSha256, ReferenceAudioFileVersion FileVersion)
{
    internal static ReferenceAudioClip Read(string path, CancellationToken token)
    {
        // Use the same read lock for decoding and hashing, so the waveform
        // and digest cannot describe different versions of a replaced file.
        using var file = File.OpenRead(path);
        var version = ReferenceAudioFileVersion.Read(file);
        using var reader = ReferenceAudioInput.Open(path, out var samples);
        var format = samples.WaveFormat;
        long expectedFrames = reader.Length / reader.WaveFormat.BlockAlign;
        if (expectedFrames <= 0) throw new InvalidDataException("Empty audio file.");
        int count = (int)Math.Clamp(Math.Ceiling(reader.TotalTime.TotalSeconds * 120), 1, 30_000);
        var peaks = new WaveformPeak[count];
        float[] buffer = ArrayPool<float>.Shared.Rent(16_384 * format.Channels);
        long frame = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int read = samples.Read(buffer, 0, 16_384 * format.Channels);
                if (read == 0) break;
                for (int i = 0; i < read; i += format.Channels, frame++)
                {
                    int bin = (int)Math.Min(count - 1, frame * (double)count / expectedFrames);
                    var peak = peaks[bin];
                    for (int channel = 0; channel < format.Channels; channel++)
                    {
                        float sample = buffer[i + channel];
                        if (float.IsFinite(sample))
                            peak = new(Math.Min(peak.Minimum, sample), Math.Max(peak.Maximum, sample));
                    }
                    peaks[bin] = peak;
                }
            }
        }
        finally { ArrayPool<float>.Shared.Return(buffer); }
        if (frame == 0) throw new InvalidDataException("Empty audio file.");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int read = file.Read(bytes);
                if (read == 0) break;
                digest.AppendData(bytes, 0, read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
        return new(path, frame / (float)format.SampleRate, peaks, Convert.ToHexString(digest.GetHashAndReset()), version);
    }

    internal FileStream OpenVerifiedFile()
    {
        var file = File.OpenRead(FilePath);
        try
        {
            if (ReferenceAudioFileVersion.Read(file) != FileVersion)
                throw new IOException("Reference audio has changed since it was loaded.");
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}

internal sealed class ReferenceAudioOutput : IDisposable
{
    private WaveOutEvent? output;
    private WaveStream? reader;
    private VolumeSampleProvider? gain;
    private float mediaAnchor;
    private long startedAt;
    private string? failedPath;

    internal bool HasPlayback => output?.PlaybackState == PlaybackState.Playing;

    // The scene ruler advances in real seconds. Per-track camera and actor
    // speed scaling applies to the animated keys, not to the reference media.
    internal string? Synchronize(ReferenceAudioClip? clip, float localTime, float volume, bool playing, bool verifyFile)
    {
        if (clip == null || !playing || localTime < 0 || localTime >= clip.Duration)
            return Stop();
        if (failedPath == clip.FilePath) return null;
        string? cleanupError = null;
        try
        {
            if (output != null && gain != null)
            {
                double actual = mediaAnchor + output.GetPosition() / (double)gain.WaveFormat.AverageBytesPerSecond;
                bool warmedUp = Stopwatch.GetElapsedTime(startedAt).TotalSeconds >= .15;
                if ((output.PlaybackState == PlaybackState.Playing || clip.Duration - localTime < .15f) &&
                    (!warmedUp || Math.Abs(actual - localTime) < .12))
                {
                    gain.Volume = volume;
                    return null;
                }
            }

            cleanupError = Release();
            using var verifiedFile = verifyFile ? clip.OpenVerifiedFile() : null;
            reader = ReferenceAudioInput.Open(clip.FilePath, out var samples);
            gain = new VolumeSampleProvider(samples) { Volume = volume };
            reader.CurrentTime = TimeSpan.FromSeconds(Math.Min(localTime, reader.TotalTime.TotalSeconds));
            mediaAnchor = (float)reader.CurrentTime.TotalSeconds;
            output = new WaveOutEvent { DesiredLatency = 70, NumberOfBuffers = 2 };
            output.Init(gain.ToWaveProvider());
            output.Play();
            startedAt = Stopwatch.GetTimestamp();
            return cleanupError;
        }
        catch (Exception ex)
        {
            string? releaseError = Release();
            failedPath = clip.FilePath;
            var error = cleanupError ?? releaseError;
            return error == null ? ex.Message : $"{ex.Message} ({error})";
        }
    }

    internal string? Stop()
    {
        failedPath = null;
        return Release();
    }

    private string? Release()
    {
        var device = output;
        var stream = reader;
        output = null;
        gain = null;
        reader = null;

        string? error = null;
        try
        {
            device?.Dispose();
        }
        catch (Exception ex)
        {
            error = ex.Message;
            // WaveOutEvent sets Stopped before reset. If reset throws, a second dispose
            // can reach buffer and callback cleanup without issuing another reset.
            if (device != null && ex is MmException { Function: "waveOutReset" })
            {
                try { device.Dispose(); }
                catch (Exception retry) { error = $"{error} ({retry.Message})"; }
            }
        }

        try { stream?.Dispose(); }
        catch (Exception ex) { error ??= ex.Message; }
        return error;
    }

    public void Dispose() => Stop();
}
