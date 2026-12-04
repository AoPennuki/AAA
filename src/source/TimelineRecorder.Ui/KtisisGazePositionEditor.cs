// Position-input methods extracted from Ktisis 0.4.1.2 TransformTable.cs.
// The host supplies a width and uses Ktisis default wheel settings.
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace TimelineRecorder.Ui;

internal sealed class KtisisGazePositionEditor
{
    private static readonly uint[] AxisColors = [0xFF3553FF, 0xFF00D154, 0xFFFF5400];
    private static readonly float FastStep = 10f;
    private static readonly float SlowStep = 0.1f;
    private const bool ScrollAllow = true;
    private const bool ScrollModifier = false;
    private bool IsUsed;
    public bool IsActive { get; private set; }
    public bool IsDeactivated { get; private set; }
    private bool WasFocused;
    private string? WasStepping;

    public bool DrawPosition(string id, ref Vector3 position, bool hasValue = true)
    {
        using var _ = ImRaii.PushId(id);
        IsUsed = false;
        IsActive = false;
        IsDeactivated = false;
        DrawLinear("##TransformTable_Pos", ref position, hasValue ? "%.3f" : "—");
        WasFocused = ImGui.IsWindowFocused();
        return IsUsed;
    }

	private bool DrawLinear(string id, ref Vector3 vec, string format) {
		var used = this.DrawXYZ(id, ref vec, 0.001f, format);
		this.IsUsed |= used;
		return used;
	}


	private bool DrawXYZ(string id, ref Vector3 vec, float speed, string format) {
		var result = false;
		var spacing = ImGui.GetStyle().ItemInnerSpacing.X;
		using var _ = ImRaii.ItemWidth((ImGui.CalcItemWidth() - spacing * 2) / 3);
		
		result |= this.DrawAxis($"{id}_X", ref vec.X, speed, AxisColors[0], format);
		ImGui.SameLine(0, spacing);
		result |= this.DrawAxis($"{id}_Y", ref vec.Y, speed, AxisColors[1], format);
		ImGui.SameLine(0, spacing);
		result |= this.DrawAxis($"{id}_Z", ref vec.Z, speed, AxisColors[2], format);
		return result;
	}

	private bool DrawAxis(string id, ref float value, float speed, uint col, string format) {
		bool result;
		bool stopStepping = false;
		using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, ImGui.GetStyle().FramePadding + new Vector2(0.1f, 0.1f))) {
			using var _ = ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 0.1f);
			using var __ = ImRaii.PushColor(ImGuiCol.Border, col);
			result = ImGui.DragFloat(id, ref value, speed, 0, 0, format, ImGuiSliderFlags.NoRoundToFormat);
			if (ScrollAllow) {
				if (ImGui.IsItemHovered() && (!ScrollModifier || ImGui.IsKeyDown(ImGuiKey.ModAlt))) {
					ImGuiP.SetItemUsingMouseWheel();
					var mw = (int)ImGui.GetIO().MouseWheel;
					if (mw != 0) {
						var step = speed * 10f; // scale steps by 1 place since its kinda slow by default
						if (ImGui.IsKeyDown(ImGuiKey.ModShift))
							step *= FastStep;
						else if (ImGui.IsKeyDown(ImGuiKey.ModCtrl))
							step *= SlowStep;

						value += mw * step;
						result = true;
						WasStepping = id;
					}
				} else if (WasStepping == id) {
					stopStepping = true;
				}
			}
		} 

		this.IsActive |= ImGui.IsItemActive();
		// if we lose focus after having been focused, say we're disabled to represent clicking out and not breaking other transformtables
		this.IsDeactivated |= ImGui.IsItemDeactivatedAfterEdit() | (WasStepping == id && stopStepping) | (this.WasFocused && !ImGui.IsWindowFocused());
		
		if (stopStepping)
			WasStepping = null;
		
		return result;
	}

}
