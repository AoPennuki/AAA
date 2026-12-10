using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorMiniWindow(TimelineController controller, PluginWindow window)
{
	private sealed record MiniTrack(string Label, float Offset, IEnumerable<MiniKey> Keys, Vector4 Color);

	private bool applyCompactSize = true;
	private bool collapseNextDraw;
	private float minimumContentHeight;

	private bool visible;
	private readonly CameraPresetPanel cameraPresets = new();

	public bool Visible
	{
		get
		{
			return visible;
		}
		set
		{
			visible = value;
		}
	}

	public void Toggle()
	{
		visible = !visible;
	}

	internal void CollapseOnNextDraw() => collapseNextDraw = true;

	public void Draw()
	{
		if (!visible) return;
		// Compact styling is scoped to this window; the main editor keeps its theme.
		float uiScale = ImGuiHelpers.GlobalScale;
		ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6, 4) * uiScale);
		ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(5, 2) * uiScale);
		ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4, 3) * uiScale);
		ImGui.PushStyleVar(ImGuiStyleVar.ItemInnerSpacing, new Vector2(3, 2) * uiScale);
		ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarSize, 10f * uiScale);
        float minimumHeight = Math.Max(140 * uiScale, minimumContentHeight);
        float minimumWidth = Math.Max(500 * uiScale, PrimaryControlsWidth(85 * uiScale) + ImGui.GetStyle().WindowPadding.X * 2);
        ImGui.SetNextWindowSizeConstraints(new Vector2(minimumWidth, minimumHeight), new Vector2(float.MaxValue, float.MaxValue));
        ImGui.SetNextWindowBgAlpha(.90f);
        UiLayout.RestoreWindow("mini");
        if (applyCompactSize && (UiLayout.Current.MiniLayoutRevision < 1 || !UiLayout.Current.Windows.ContainsKey("mini")))
        {
            float width = UiLayout.Current.Windows.TryGetValue("mini", out var saved) && saved.IsValid ? saved.Width : 620 * uiScale;
            ImGui.SetNextWindowSize(new Vector2(Math.Max(minimumWidth, width), minimumHeight), ImGuiCond.Always);
        }
		if (collapseNextDraw)
		{
			ImGui.SetNextWindowCollapsed(true, ImGuiCond.Always);
			collapseNextDraw = false;
		}
		string title = $"{Plugin.ProductName} · {UiText.T("简易录制", "Recorder")}";
		bool open = ImGui.Begin(title + "###aaa_mini_window", ref visible,
			ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
		applyCompactSize = false;
		if (open)
		{
			// Reset the old per-window .85 scale; use the user's normal Dalamud font.
			ImGui.SetWindowFontScale(1f);
            UiLayout.Current.MiniLayoutRevision=1;
			UiLayout.Current.StartupMode="mini";UiLayout.ObserveWindow("mini");
			if (!window.DrawWindowSwitchOverlay("mini", window.ShowMainWindow, title))
				window.DrawMiniPathAndMultiplayerControls();
			DrawPrimaryControls();
			DrawMiniTimeline();
            DrawMiniKeyEditor();
			window.DrawFilePicker();
		}
		ImGui.End();
		ImGui.PopStyleVar(5);
	}

	private static string[] ToolbarLabels() => new[]
    {
        UiText.T("停相机", "Stop Cam"), UiText.T("镜头", "Camera", "カメラ"), UiText.T("位移", "Root", "ルート"),
        UiText.T("动画帧", "Anim Key", "アニメーションキー"), UiText.T("预设", "Presets", "プリセット"), UiText.T("清理", "Clear", "消去"), UiText.T("保留", "Layout", "レイアウト")
    };
    private static float PrimaryControlsWidth(float actorWidth)
    {
        float iconWidth=26f/24f*ImGui.GetFrameHeight();
        float freeWidth=ImGui.GetFrameHeight()+ImGui.GetStyle().ItemInnerSpacing.X+ImGui.CalcTextSize(UiText.T("自由相机","Free Camera", "フリーカメラ")).X;
        float lockWidth=ImGui.GetFrameHeight()+ImGui.GetStyle().ItemInnerSpacing.X+ImGui.CalcTextSize(PluginWindow.FreeCameraLockLabel).X;
        return iconWidth*4 + actorWidth + freeWidth + lockWidth + ToolbarLabels().Sum(label=>ImGui.CalcTextSize(label).X+ImGui.GetStyle().FramePadding.X*2) + ImGui.GetStyle().ItemSpacing.X*13;
    }
    private bool MiniButton(string label,string tooltip,bool enabled=true)
    {
        ImGui.SameLine();bool clicked=Button(label,enabled);
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))ImGui.SetTooltip(tooltip);
        return clicked;
    }
    private void DrawPrimaryControls()
    {
        float scale=ImGui.GetFrameHeight()/24f;
        float actorWidth=Math.Clamp(ImGui.GetContentRegionAvail().X-PrimaryControlsWidth(0),85*ImGuiHelpers.GlobalScale,110*ImGuiHelpers.GlobalScale);
        if(DirectorPlaybackIcons.Button("mini_from_start",DirectorPlaybackIcon.FromStart,UiText.T("从头播放","Play From Start", "先頭から再生"),controller.HasAnyTimelineKeyframes,scale:scale))
        {controller.SetDirectorCurrentTime(0,evaluate:true);controller.PlayDirector();}
        ImGui.SameLine();
        if(DirectorPlaybackIcons.Button("mini_play",DirectorPlaybackIcon.Play,UiText.T("从当前时间播放","Play From Current", "現在位置から再生"),!controller.IsDirectorPlaying&&(controller.HasAnyTimelineKeyframes||controller.IsPlaybackPaused),scale:scale))controller.PlayDirector();
        ImGui.SameLine();
        if(DirectorPlaybackIcons.Button("mini_pause",DirectorPlaybackIcon.Stop,
            UiText.T("暂停播放并重置动画（保留自由相机）", "Pause and reset animation; keep FreeCam", "再生停止・アニメーションをリセット（フリーカメラは維持）"),
            scale:scale))controller.PausePlaybackAndResetAnimations();
        ImGui.SameLine();
        if(DirectorPlaybackIcons.Button("mini_record",DirectorPlaybackIcon.Record,controller.IsActorWorkspaceRecording?UiText.T("停止录制","Stop Recording", "記録を停止"):UiText.T("录制列表中的全部角色","Record All Listed Actors"),controller.IsActorWorkspaceRecording||controller.ActorWorkspaceEntries.Count>0,controller.IsActorWorkspaceRecording,scale))
        {
            if(controller.IsActorWorkspaceRecording)controller.StopActorWorkspaceRecord();
            else window.TryUiAction(controller.StartActorWorkspaceRecord);
        }
        ImGui.SameLine();DrawActorQuickSelect(actorWidth);
        ImGui.SameLine();bool free=controller.IsCameraFreeCamEnabled;
        if(ImGui.Checkbox(UiText.T("自由相机","Free Camera", "フリーカメラ"),ref free))window.TryUiAction(()=>controller.SetCameraFreeCamEnabled(free));
        ImGui.SameLine();
        window.DrawFreeCameraCharacterLock();
        if(MiniButton(controller.IsCameraRecording?UiText.T("停相机","Stop Cam"):UiText.T("录相机","Cam REC", "カメラ録画"),UiText.T("开始/停止录制相机","Start/Stop Camera Recording")))
        {if(controller.IsCameraRecording)controller.StopCameraRecord();else controller.StartCameraRecord();}
        if(MiniButton(UiText.T("镜头","Camera", "カメラ"),UiText.T("添加相机关键帧","Add Camera Keyframe", "カメラキーを追加")))window.TryUiAction(()=>controller.AddCameraKeyframeGroup());
        if(MiniButton(UiText.T("位移","Root", "ルート"),UiText.T("添加根位移关键帧","Add Root Motion Keyframe", "ルート移動キーを追加"),controller.SelectedActorWorkspaceEntry!=null))
            window.TryUiAction(()=>{controller.ReadCurrentActorToManual();controller.AddActorKeyframeAtCurrentTime();controller.CaptureCurrentRootToSelectedWorkspaceEntry();});
        if (MiniButton(UiText.T("动画帧", "Anim Key", "アニメーションキー"), UiText.T("在当前时间添加动画 ID 关键帧", "Add an animation ID key at the playhead"),
            controller.SelectedActorWorkspaceEntry != null && CanEditMiniKeys))
            OpenMiniKeyEditor(null, controller.DirectorCurrentTime);
        if(MiniButton(UiText.T("预设","Presets", "プリセット"),UiText.T("运镜预设","Camera Motion Presets", "カメラワークのプリセット")))ImGui.OpenPopup("mini_motion_presets");
        ImGui.SetNextWindowSizeConstraints(new Vector2(200, 0), new Vector2(Math.Max(200, ImGui.GetWindowWidth() - 16), float.MaxValue));
        if (ImGui.BeginPopup("mini_motion_presets"))
        {
            cameraPresets.Draw(controller);
            ImGui.EndPopup();
        }
        if(MiniButton(UiText.T("清理","Clear", "消去"),UiText.T("清理相机与角色轨道关键帧","Clear Camera and Actor Timeline Keys"),controller.HasNonWorldTimelineKeyframes))controller.ClearAllTimelineTracks();
        if(MiniButton(UiText.T("保留","Layout", "レイアウト"),UiText.T("保留界面配置","Keep UI Layout", "レイアウトを保存")))UiLayout.Save();
        window.DrawCameraRecordingWarning();
    }
    private void DrawActorQuickSelect(float width)
    {
        var selected=controller.SelectedActorWorkspaceEntry;
        int index=selected==null?-1:controller.ActorWorkspaceEntries.ToList().FindIndex(actor=>actor.Id==selected.Id);
        string text=selected==null?UiText.T("选择角色","Select Actor", "キャラクターを選択"):$"{index+1} | {selected.DisplayName}";
        ImGui.SetNextItemWidth(width);
        float popupHeight=Math.Min(ImGui.GetWindowSize().Y,200*ImGuiHelpers.GlobalScale);
        ImGui.SetNextWindowSizeConstraints(new Vector2(240*ImGuiHelpers.GlobalScale,0),new Vector2(360*ImGuiHelpers.GlobalScale,popupHeight));
        if(!ImGui.BeginCombo("##mini_actor_quick_select",text,ImGuiComboFlags.HeightRegular))
        {
            if(ImGui.IsItemHovered())ImGui.SetTooltip(UiText.T("选择已添加角色，或从列表添加附近角色。","Select a listed actor, or add a nearby actor.")+"\n"+text);
            return;
        }
        if(controller.ActorWorkspaceEntries.Count>0)
        {
            ImGui.TextDisabled(UiText.T("已添加角色","Listed Actors", "登録済みキャラクター"));
            for(int i=0;i<controller.ActorWorkspaceEntries.Count;i++)
            {
                var actor=controller.ActorWorkspaceEntries[i];bool active=actor.Id==selected?.Id;
                if(ImGui.Selectable($"{i+1} | {actor.DisplayName}##mini_actor_{actor.Id}",active))controller.SelectActorWorkspaceEntry(actor.Id);
                if(active)ImGui.SetItemDefaultFocus();
            }
            ImGui.Separator();
        }
        ImGui.TextDisabled(UiText.T("添加附近角色","Add Nearby Actor", "近くのキャラクターを追加"));
        var available=controller.GetActorPickerChoices().Where(choice=>!controller.HasActorWorkspaceBinding(choice.Binding)).ToArray();
        if(available.Length==0)ImGui.TextDisabled(UiText.T("当前没有可添加的角色。","No actors are available to add."));
        foreach(var choice in available)
        {
            var binding=choice.Binding;string distance=choice.Distance is {} value?$"{value:0.0}m":"--";
            if(!ImGui.Selectable($"{binding.Name}    {distance}##mini_add_actor_{binding.ObjectIndex}"))continue;
            window.TryUiAction(()=>controller.AddActorWorkspaceEntry(binding));break;
        }
        ImGui.EndCombo();
    }

	private void DrawMiniTimeline()
	{
		float num = Math.Max(1f, controller.DirectorViewDuration);
		float v = Math.Clamp(controller.DirectorCurrentTime, 0f, num);
        Vector2 scrubSize=new(Math.Max(1,ImGui.GetContentRegionAvail().X),6*ImGuiHelpers.GlobalScale);
        ImGui.InvisibleButton("##mini_playhead",scrubSize);
        Vector2 scrubMin=ImGui.GetItemRectMin(),scrubMax=ImGui.GetItemRectMax();
        var scrubDraw=ImGui.GetWindowDrawList();
        scrubDraw.AddRectFilled(scrubMin,scrubMax,ImGui.GetColorU32(new Vector4(.3f,.3f,.34f,.8f)),3);
        scrubDraw.AddRectFilled(scrubMin,new Vector2(scrubMin.X+scrubSize.X*v/num,scrubMax.Y),ImGui.GetColorU32(new Vector4(.2f,.65f,1,.85f)),3);
        if(ImGui.IsItemActive()&&(ImGui.IsMouseClicked(ImGuiMouseButton.Left)||ImGui.IsMouseDragging(ImGuiMouseButton.Left)))
            controller.SetDirectorCurrentTime(Math.Clamp((ImGui.GetIO().MousePos.X-scrubMin.X)/scrubSize.X*num,0,num),evaluate:true);
        if(ImGui.IsItemHovered())ImGui.SetTooltip($"{controller.DirectorCurrentTime:0.000}s");
        float rowHeight=ImGui.GetTextLineHeight()+2*ImGuiHelpers.GlobalScale;
        float canvasHeight=rowHeight*4+2;
        minimumContentHeight=ImGui.GetCursorPosY()+canvasHeight+ImGui.GetStyle().ScrollbarSize+ImGui.GetStyle().WindowPadding.Y+ImGui.GetStyle().ItemSpacing.Y;
		if (!ImGui.BeginChild("mini_director_timeline_scroll", new Vector2(0f, ImGui.GetContentRegionAvail().Y), border: false, ImGuiWindowFlags.HorizontalScrollbar))
		{
			ImGui.EndChild();
			return;
		}
		float labelWidth = Math.Max(ImGui.CalcTextSize(UiText.T("角色动作", "Actor Actions", "キャラクターのアクション")).X, ImGui.CalcTextSize(UiText.T("根位移", "Root Motion", "ルート移動")).X) + ImGui.GetStyle().FramePadding.X * 3;
		float x = Math.Max(ImGui.GetContentRegionAvail().X, labelWidth + num * ImGui.GetFontSize() * 3.5f);
		ImGui.InvisibleButton(size: new Vector2(x, canvasHeight), strId: "mini_director_timeline");
		Vector2 itemRectMin = ImGui.GetItemRectMin();
		Vector2 itemRectMax = ImGui.GetItemRectMax();
		ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
		uint colorU = ImGui.GetColorU32(new Vector4(0.035f, 0.035f, 0.05f, 0.55f));
		uint colorU2 = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.10f));
		windowDrawList.AddRectFilled(itemRectMin, itemRectMax, colorU, 3f);
		windowDrawList.AddRect(itemRectMin, itemRectMax, colorU2, 3f);
		float num2 = itemRectMin.X + labelWidth;
		float num3 = itemRectMax.X - 8f;
		float num4 = Math.Max(1f, num3 - num2);
		uint colorU3 = ImGui.GetColorU32(ImGuiCol.TextDisabled);
		uint colorU4 = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.12f));
		uint colorU5 = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.22f));
		float[] array = new float[5] { 0f, 0.25f, 0.5f, 0.75f, 1f };
		foreach (float num5 in array)
		{
			float num6 = num2 + num4 * num5;
			windowDrawList.AddLine(new Vector2(num6, itemRectMin.Y + rowHeight), new Vector2(num6, itemRectMax.Y - 6f), colorU4);
			Vector2 pos = new Vector2(num6 + 2f, itemRectMin.Y + 3f);
			ImU8String text = new ImU8String(1, 1);
			text.AppendFormatted(num * num5, "0.#");
			text.AppendLiteral("s");
			windowDrawList.AddText(pos, colorU3, text);
		}
        var tracks = GetMiniTracks(rowHeight);
        var hoveredKey = HandleMiniTimeline(tracks, itemRectMin, num2, num4, rowHeight, num);
        foreach (var track in tracks)
        {
            float y = itemRectMin.Y + track.Offset;
            windowDrawList.AddText(new Vector2(itemRectMin.X + 8f, y - ImGui.GetFontSize() * .5f), colorU3, track.Label);
            windowDrawList.AddLine(new Vector2(num2, y), new Vector2(num3, y), colorU5);
            foreach (var key in track.Keys)
            {
                float time = draggingKey?.Identity == key.Identity ? dragPreviewTime : key.Time;
                float keyX = num2 + Math.Clamp(time / num, 0f, 1f) * num4;
                bool selected = selectedMiniKey == key.Identity;
                uint color = ImGui.GetColorU32(selected ? new Vector4(1f, .92f, .64f, 1f) : track.Color);
                float halfWidth = selected || hoveredKey?.Identity == key.Identity ? 4f : 2f;
                float halfHeight = ImGui.GetFontSize() * .5f;
                windowDrawList.AddRectFilled(new Vector2(keyX - halfWidth, y - halfHeight), new Vector2(keyX + halfWidth, y + halfHeight), color, 1f);
            }
        }
		float num9 = num2 + Math.Clamp(controller.DirectorCurrentTime / num, 0f, 1f) * num4;
		uint colorU7 = ImGui.GetColorU32(new Vector4(0.2f, 0.72f, 1f, 1f));
		windowDrawList.AddLine(new Vector2(num9, itemRectMin.Y + rowHeight), new Vector2(num9, itemRectMax.Y - 5f), colorU7, 2f);
        string timeLabel=$"{controller.DirectorCurrentTime:0.000}s";
        float labelX=Math.Clamp(num9+4,num2,Math.Max(num2,num3-ImGui.CalcTextSize(timeLabel).X));
        windowDrawList.AddRectFilled(new Vector2(labelX,itemRectMin.Y),new Vector2(labelX+ImGui.CalcTextSize(timeLabel).X,itemRectMin.Y+rowHeight),ImGui.GetColorU32(new Vector4(.035f,.035f,.05f,.95f)));
        windowDrawList.AddText(new Vector2(labelX,itemRectMin.Y+2),colorU7,timeLabel);

		ImGui.EndChild();
	}

	private static bool Button(string label, bool enabled)
	{
		if (!enabled)
		{
			ImGui.BeginDisabled();
		}
		bool flag = ImGui.Button(label);
		if (!enabled)
		{
			ImGui.EndDisabled();
		}
		return enabled & flag;
	}
}
