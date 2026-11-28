#nullable enable
using System.IO;
using Dalamud.Bindings.ImGui;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTransportPanel
{
    private bool audioStartUndo, audioVolumeUndo;

    private void DrawReferenceAudioControls()
    {
        if (RowButton(UiText.T("参考音轨", "Reference Audio", "参照音声")))
            ImGui.OpenPopup("reference_audio_controls");
        if (!ImGui.BeginPopup("reference_audio_controls")) return;
        if (ImGui.Button(UiText.T("导入 WAV / MP3", "Import WAV / MP3")))
        {
            string current = controller.ReferenceAudio?.FilePath ?? controller.SceneProjectPath;
            window.OpenLoadFile(UiText.T("导入参考音频", "Import Reference Audio", "参照音声を読み込む"), [".wav", ".mp3"], current,
                controller.BeginReferenceAudioImport);
            ImGui.CloseCurrentPopup();
        }
        if (controller.ReferenceAudioLoading) ImGui.TextDisabled(UiText.T("正在读取音频波形…", "Reading audio waveform…"));
        if (controller.ReferenceAudio is { } reference)
        {
            ImGui.TextUnformatted(Path.GetFileName(reference.FilePath));
            if (controller.ReferenceAudioWaveform is { } clip)
                ImGui.TextDisabled($"{clip.Duration:0.000}s");
            float start = reference.StartTime;
            ImGui.SetNextItemWidth(130);
            if (ImGui.DragFloat(UiText.T("音频起点", "Audio Start"), ref start, .01f, 0, 0, "%.3fs"))
            {
                controller.UpdateReferenceAudioSettings(start, reference.Volume, remember: !audioStartUndo);
                audioStartUndo = true;
            }
            if (!ImGui.IsItemActive()) audioStartUndo = false;
            if (ImGui.SmallButton(UiText.T("移到播放头", "Start at Playhead")))
                controller.UpdateReferenceAudioSettings(controller.DirectorCurrentTime, reference.Volume, remember: true);
            float volume = reference.Volume * 100;
            ImGui.SetNextItemWidth(130);
            if (ImGui.SliderFloat(UiText.T("音量", "Volume", "音量"), ref volume, 0, 100, "%.0f%%"))
            {
                controller.UpdateReferenceAudioSettings(reference.StartTime, volume / 100, remember: !audioVolumeUndo);
                audioVolumeUndo = true;
            }
            if (!ImGui.IsItemActive()) audioVolumeUndo = false;
            if (ImGui.Button(UiText.T("移除音轨", "Remove Audio", "音声を取り除く"))) controller.RemoveReferenceAudio();
        }
        if (controller.ReferenceAudioError is { } error)
        {
            ImGui.TextUnformatted(UiText.T("音频不可用", "Audio unavailable"));
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(error);
        }
        ImGui.EndPopup();
    }
}
