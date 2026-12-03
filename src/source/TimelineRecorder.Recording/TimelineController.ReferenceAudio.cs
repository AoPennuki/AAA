#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private sealed record AudioLoad(SceneAudioReference Reference, bool Import, Task<AudioLoadResult> Task, CancellationTokenSource Cancel);
    private sealed record AudioLoadResult(ReferenceAudioClip? Clip, string? Error);
    private readonly ReferenceAudioOutput referenceAudioOutput = new();
    private AudioLoad? pendingReferenceAudio;

    internal SceneAudioReference? ReferenceAudio { get; private set; }
    internal ReferenceAudioClip? ReferenceAudioWaveform { get; private set; }
    private string? referenceAudioLoadError;
    private string? referenceAudioPlaybackError;
    internal string? ReferenceAudioError => referenceAudioLoadError ?? referenceAudioPlaybackError;
    internal bool ReferenceAudioLoading => pendingReferenceAudio != null;
    private float ReferenceAudioEnd => ReferenceAudio is { } reference && ReferenceAudioWaveform is { } clip
        ? reference.StartTime + clip.Duration : 0;

    internal void BeginReferenceAudioImport(string path)
    {
        var reference = new SceneAudioReference(Path.GetFullPath(path));
        if (reference.Normalize() == null) { referenceAudioLoadError = "WAV / MP3"; return; }
        StartReferenceAudioLoad(reference, import: true);
    }

    private void StartReferenceAudioLoad(SceneAudioReference reference, bool import)
    {
        CancelReferenceAudioLoad();
        referenceAudioLoadError = null;
        var source = new CancellationTokenSource();
        var token = source.Token;
        var job = Task.Run(() =>
        {
            try { return new AudioLoadResult(ReferenceAudioClip.Read(reference.FilePath, token), null); }
            catch (OperationCanceledException) { return new AudioLoadResult(null, null); }
            catch (Exception ex) { return new AudioLoadResult(null, ex.Message); }
        });
        pendingReferenceAudio = new(reference, import, job, source);
    }

    private void CancelReferenceAudioLoad()
    {
        if (pendingReferenceAudio is not { } pending) return;
        pendingReferenceAudio = null;
        pending.Cancel.Cancel();
        pending.Cancel.Dispose();
    }

    private void PollReferenceAudioLoad()
    {
        if (pendingReferenceAudio is not { Task.IsCompletedSuccessfully: true } pending) return;
        pendingReferenceAudio = null;
        pending.Cancel.Dispose();
        var result = pending.Task.Result;
        if (result.Clip == null)
        {
            referenceAudioLoadError = result.Error;
            return;
        }
        if (pending.Import)
        {
            BeginTimelineEdit();
            ReferenceAudio = (ReferenceAudio ?? pending.Reference) with { FilePath = pending.Reference.FilePath };
        }
        referenceAudioPlaybackError = null;
        StopReferenceAudio();
        ReferenceAudioWaveform = result.Clip;
        referenceAudioLoadError = null;
    }

    internal void UpdateReferenceAudioSettings(float startTime, float volume, bool remember)
    {
        if (ReferenceAudio is not { } reference || !float.IsFinite(startTime) || !float.IsFinite(volume)) return;
        var next = reference with { StartTime = Math.Clamp(startTime, 0, SceneAudioReference.MaxStartTime), Volume = Math.Clamp(volume, 0, 1) };
        if (next == reference) return;
        if (remember) BeginTimelineEdit();
        if (next.StartTime != reference.StartTime) StopReferenceAudio();
        ReferenceAudio = next;
    }

    internal void RemoveReferenceAudio()
    {
        if (ReferenceAudio == null)
        {
            CancelReferenceAudioLoad();
            referenceAudioLoadError = null;
            return;
        }
        BeginTimelineEdit();
        RestoreReferenceAudio(null);
    }

    private void RestoreReferenceAudio(SceneAudioReference? reference)
    {
        if (reference != null && ReferenceAudio == reference &&
            (ReferenceAudioWaveform != null || pendingReferenceAudio != null)) return;
        CancelReferenceAudioLoad();
        referenceAudioLoadError = referenceAudioPlaybackError = null;
        StopReferenceAudio();
        ReferenceAudio = reference;
        if (ReferenceAudioWaveform?.FilePath == reference?.FilePath) return;
        ReferenceAudioWaveform = null;
        if (reference != null) StartReferenceAudioLoad(reference, import: false);
    }

    private SceneAudioReference? ArchiveReferenceAudio()
    {
        if (ReferenceAudio is not { } reference) return null;
        string directory = Path.GetDirectoryName(Path.GetFullPath(SceneProjectPath))!;
        return reference with { FilePath = Path.GetRelativePath(directory, reference.FilePath) };
    }

    private void LoadReferenceAudio(SceneAudioReference? reference, string projectPath)
    {
        CancelReferenceAudioLoad();
        if (reference == null) { RestoreReferenceAudio(null); return; }
        try
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
            RestoreReferenceAudio(reference with { FilePath = Path.GetFullPath(reference.FilePath, directory) });
        }
        catch (ArgumentException ex)
        {
            RestoreReferenceAudio(null);
            referenceAudioLoadError = ex.Message;
        }
    }

    private void StopReferenceAudio()
    {
        if (referenceAudioOutput.Stop() is { } error) referenceAudioPlaybackError = error;
    }

    private void UpdateReferenceAudio()
    {
        var reference = ReferenceAudio;
        bool play = IsDirectorPlaying && (!roomDirectorOwnsPlayback ||
            !ReferenceAudioLoading && CurrentRoomDirectorAudio == roomDirectorPlaybackAudio);
        string? error = referenceAudioOutput.Synchronize(ReferenceAudioWaveform,
            DirectorCurrentTime - (reference?.StartTime ?? 0), reference?.Volume ?? 1, play,
            verifyFile: roomDirectorOwnsPlayback);
        if (error != null) referenceAudioPlaybackError = error;
        else if (referenceAudioOutput.HasPlayback) referenceAudioPlaybackError = null;
    }
}
