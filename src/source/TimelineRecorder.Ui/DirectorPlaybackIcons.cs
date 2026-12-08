using System.Numerics;
using Dalamud.Bindings.ImGui;
namespace TimelineRecorder.Ui;

internal enum DirectorPlaybackIcon { Play, Stop, FromStart, Record, Pause }
internal static class DirectorPlaybackIcons
{
	public static bool Button(string id, DirectorPlaybackIcon icon, string tooltip, bool enabled = true, bool active = false, float scale = 1)
	{
		ImGui.PushStyleColor(ImGuiCol.Button, active ? new Vector4(.6f, .08f, .12f, .6f) : Vector4.Zero);
		ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(.7f, .75f, .85f, .25f));
		ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(.7f, .75f, .85f, .4f));
		if (!enabled) ImGui.BeginDisabled();
		bool clicked = ImGui.Button("##" + id, new Vector2(26, 24)*scale);
		var draw = ImGui.GetWindowDrawList();
		Vector2 c = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * .5f;
		uint color = ImGui.GetColorU32(icon == DirectorPlaybackIcon.Record ? new Vector4(1, .23f, .28f, 1) : new Vector4(.94f, .94f, .97f, 1));
		switch (icon)
		{
		case DirectorPlaybackIcon.Pause:
			draw.AddRectFilled(c + new Vector2(-5, -6)*scale, c + new Vector2(-2, 6)*scale, color);
			draw.AddRectFilled(c + new Vector2(2, -6)*scale, c + new Vector2(5, 6)*scale, color); break;
		case DirectorPlaybackIcon.Play:
			draw.AddTriangleFilled(c + new Vector2(-4, -6)*scale, c + new Vector2(-4, 6)*scale, c + new Vector2(6, 0)*scale, color); break;
		case DirectorPlaybackIcon.Stop:
			draw.AddRectFilled(c - new Vector2(5)*scale, c + new Vector2(5)*scale, color, scale); break;
		case DirectorPlaybackIcon.FromStart:
			draw.AddLine(c + new Vector2(-6, -6)*scale, c + new Vector2(-6, 6)*scale, color, 2*scale);
			draw.AddTriangleFilled(c + new Vector2(5, -6)*scale, c + new Vector2(5, 6)*scale, c + new Vector2(-3, 0)*scale, color); break;
		case DirectorPlaybackIcon.Record:
			draw.AddCircleFilled(c, 5*scale, color, 20); break;
		}
		if (!enabled) ImGui.EndDisabled();
		if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(tooltip);
		ImGui.PopStyleColor(3);
		return enabled && clicked;
	}
}
