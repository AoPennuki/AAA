using System.Numerics;
using System.Runtime.CompilerServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Brio.UI.Theming;
namespace Brio.UI.Controls.Stateless;
public static partial class ImBrio
{
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool FontIconButton(string id, FontAwesomeIcon icon, string? tooltip = null, bool enabled = true, bool bordered = true, uint? textColor = null, Vector2? size = null)
    {
        bool wasClicked = false;

        if(size.HasValue == false)
            size = new Vector2(25);

        if(!enabled)
            ImGui.BeginDisabled();

        if(!bordered)
            ImGui.PushStyleColor(ImGuiCol.Button, UIConstants.Transparent);

        if(textColor.HasValue)
            ImGui.PushStyleColor(ImGuiCol.Text, textColor.Value);

        using(ImRaii.PushFont(UiBuilder.IconFont))
        {
            if(ImGui.Button($"{icon.ToIconString()}###{id}", size.Value * ImGuiHelpers.GlobalScale))
                wasClicked = true;
        }

        if(textColor.HasValue)
            ImGui.PopStyleColor();

        if(!bordered)
            ImGui.PopStyleColor();

        if(tooltip != null)
            AttachToolTip(tooltip);

        if(!enabled)
            ImGui.EndDisabled();

        return wasClicked;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool ToggelButton(string lable, Vector2 size, bool isToggled, uint toggledColor = 0, string hoverText = "")
    {
        if(toggledColor == 0) toggledColor = ThemeManager.CurrentTheme.Accent.AccentColor;

        if(isToggled)
            ImGui.PushStyleColor(ImGuiCol.Button, toggledColor);

        bool clicked = ImGui.Button(lable, size * ImGuiHelpers.GlobalScale);

        if(isToggled)
            ImGui.PopStyleColor();

        if(string.IsNullOrEmpty(hoverText) == false)
        {
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip(hoverText);
        }

        return clicked;
    }

}
