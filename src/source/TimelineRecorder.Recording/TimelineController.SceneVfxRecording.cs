#nullable enable
using System;
using TimelineRecorder.Game;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private SceneVfxTake? sceneVfxTake;
    internal Func<Guid, NativeSceneVfxFrame?>? ReadNativeSceneVfx { private get; set; }
    internal bool IsSceneVfxRecording => sceneVfxTake != null;
    private string? sceneVfxRecordingResult;

    internal string? SceneVfxRecordingStatus => sceneVfxTake is not { } take ? sceneVfxRecordingResult
        : take.HasRead ? $"正在录制场景 VFX · {take.Count} 个 · {take.Time:0.000}s"
        : "正在等待已加载场景的 VFX。";

    internal void StartSceneVfxRecording() => BeginSceneVfxRecording(workspace: IsActorWorkspaceRecording);

    private void BeginSceneVfxRecording(bool workspace)
    {
        if (sceneVfxTake != null || IsDirectorPlaying || ReadNativeSceneVfx == null) return;
        sceneVfxTake = new(workspace ? actorWorkspaceRecordTime : DirectorCurrentTime, workspace);
        sceneVfxRecordingResult = null;
    }

    private void UpdateSceneVfxRecording(float elapsed)
    {
        if (sceneVfxTake is not { } take) return;
        var frame = ReadNativeSceneVfx?.Invoke(take.Id);
        if (frame != null && take.Layout != 0 && take.Layout != frame.Layout)
        {
            StopSceneVfxRecording();
            return;
        }
        take.Time = take.Workspace ? actorWorkspaceRecordTime : take.Time + elapsed;
        if (frame != null) take.Observe(frame);
    }

    internal void StopSceneVfxRecording()
    {
        if (sceneVfxTake is not { } take) return;
        sceneVfxTake = null;
        var clips = take.Finish();
        if (clips.Length > 0)
        {
            PushSceneTransferHistory(clips);
            sceneObjects.AddRange(clips);
        }
        sceneVfxRecordingResult = clips.Length > 0 ? $"已录制 {clips.Length} 个场景 VFX。"
            : take.HasRead ? "这段录制没有出现新的场景 VFX。" : "录制期间未读到已加载的场景 VFX。";
    }
}
