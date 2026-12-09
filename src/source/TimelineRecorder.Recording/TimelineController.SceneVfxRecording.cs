#nullable enable
using System;
using TimelineRecorder.Game;
using TimelineRecorder.Ui;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private SceneVfxTake? sceneVfxTake;
    internal Func<Guid, NativeSceneVfxFrame?>? ReadNativeSceneVfx { private get; set; }
    internal bool IsSceneVfxRecording => sceneVfxTake != null;
    private string? sceneVfxRecordingResult;

    internal string? SceneVfxRecordingStatus => sceneVfxTake is not { } take ? sceneVfxRecordingResult
        : take.HasRead ? UiText.T($"场景录制 · {take.Count} 段 · {take.Time:0.000}s",
            $"Scene capture · {take.Count} clips · {take.Time:0.000}s", $"シーン収録 · {take.Count} クリップ · {take.Time:0.000}s")
        : UiText.T("等待场景加载。", "Waiting for the scene to load.", "シーンの読み込みを待機中です。");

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
        sceneVfxRecordingResult = clips.Length > 0
            ? UiText.T($"已录制 {take.ModelCount} 段模型和 {clips.Length - take.ModelCount} 段特效。",
                $"Captured {take.ModelCount} model clips and {clips.Length - take.ModelCount} VFX clips.",
                $"モデル {take.ModelCount} クリップと VFX {clips.Length - take.ModelCount} クリップを収録しました。")
            : UiText.T("未录到场景模型或特效变化。", "No changes to scene models or VFX were captured.",
                "シーンモデルや VFX の変化は収録されませんでした。");
        if (take.ModelCapacityReached)
            sceneVfxRecordingResult += " " + UiText.T("已达到本次模型录制容量。", "The model capture limit was reached.",
                "このモデル収録の上限に達しました。");
    }
}
