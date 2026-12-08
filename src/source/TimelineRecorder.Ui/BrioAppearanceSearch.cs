using System;
using System.Linq;
using Brio.Game.Actor.Appearance;
using Brio.Resources;
using Brio.Resources.Extra;
using Brio.Resources.Sheets;
using Brio.UI.Controls.Selectors;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Game.ClientState.Objects.Enums;
using TimelineRecorder.Game;

namespace TimelineRecorder.Ui;

// AAA supplies the popup/target; lists, slot filters, icon grids and palettes
// are the original Brio selectors and game-sheet readers.
internal sealed class BrioAppearanceSearch
{
    private GearSelector? gear;
    internal static bool SearchButton(string id)
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
            return ImGui.Button(FontAwesomeIcon.Search.ToIconString() + "###" + id);
    }

    internal ModelDatabase.ModelInfo? DrawGear(string id, ActorEquipSlot slot, ulong model, ushort dataPath = 0)
    {
        if (SearchButton(id))
        {
            var database = GameDataProvider.Instance.ModelDatabase;
            gear ??= new GearSelector("aaa_equipment");
            var selected = (slot & ActorEquipSlot.Weapons) != 0
                ? database.GetModelById(new FFXIVClientStructs.FFXIV.Client.Game.Character.WeaponModelId { Value = model }, slot)
                : database.GetModelById(new FFXIVClientStructs.FFXIV.Client.Game.Character.EquipmentModelId { Value = (uint)model }, slot);
            gear.SetGearSelect(selected?.DataPaths?.Contains(dataPath) == false ? null : selected, slot, dataPath);
            ImGui.OpenPopup(id + "_popup");
        }
        if (!ImGui.BeginPopup(id + "_popup"))
            return null;
        gear?.Draw();
        var choice = gear?.SoftSelectionChanged == true ? gear.SoftSelected : null;
        if (gear?.SelectionChanged == true) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
        return choice;
    }

    internal static unsafe bool DrawCustomize(string id, ref ActorCustomize customize, BrioCharaMakeType.Menu menu, ushort dataPath)
    {
        if (SearchButton(id)) ImGui.OpenPopup(id + "_popup");
        if (!ImGui.BeginPopup(id + "_popup")) return false;
        bool changed = false;
        try
        {
            ImGui.TextUnformatted(menu.Title);
            var index = menu.CustomizeIndex;
            int value = index switch {
                CustomizeIndex.EyeShape => customize.RealEyeShape,
                CustomizeIndex.LipStyle => customize.RealLipStyle,
                CustomizeIndex.Facepaint => customize.RealFacepaint,
                _ => customize.Data[(int)index]
            };
            ImGui.SetNextItemWidth(-1);
            changed = ImGui.InputInt("ID", ref value, 1, 10, default, ImGuiInputTextFlags.EnterReturnsTrue);
            var human = GameDataProvider.Instance.HumanData;
            uint[]? colors = index switch {
                CustomizeIndex.EyeColor or CustomizeIndex.EyeColor2 or CustomizeIndex.FaceFeaturesColor => human.GetEyeColors(),
                CustomizeIndex.HairColor => human.GetHairColors(customize.Tribe, customize.Gender),
                CustomizeIndex.HairColor2 => human.GetHairHighlightColors(),
                CustomizeIndex.SkinColor => human.GetSkinColors(customize.Tribe, customize.Gender),
                CustomizeIndex.LipColor when menu.Type == BrioCharaMakeType.MenuType.Color => human.GetLipColors(),
                CustomizeIndex.FacepaintColor => human.GetFacepaintColors(), _ => null
            };
            if (colors != null) changed |= ImBrio.DrawColorSelector(id, colors, ref value);
            else if (index is CustomizeIndex.HairStyle or CustomizeIndex.Facepaint)
            {
                var entries = (index == CustomizeIndex.HairStyle ? BrioHairMakeType.GetHairStyles(customize) : BrioHairMakeType.GetFacePaints(customize))
                    .Where(x => x.FeatureID > 0).Select(x => new ImBrio.IconSelectorEntry(x.FeatureID, x.Icon));
                if (index == CustomizeIndex.HairStyle)
                {
                    // Only offer Evercold hair the client actually links for this race/tribe/gender.
                    var nativeHair = BrioHairMakeType.GetHairStyles(customize)
                        .Where(x => x.FeatureID > 0).Select(x => (int)x.FeatureID).ToHashSet();
                    entries = entries.Concat(EvercoldCharacterCatalog.HairFor(GameDataProvider.Instance, dataPath)
                        .Where(x => nativeHair.Contains(x.Id))
                        .Select(x => new ImBrio.IconSelectorEntry(x.Id, x.Icon))).DistinctBy(x => x.Id);
                }
                else
                    entries = entries.Prepend(new ImBrio.IconSelectorEntry(0, 0));
                changed |= ImBrio.DrawIconSelector(id, entries.ToArray(), ref value, columns: 6);
            }
            else if (index == CustomizeIndex.FaceFeatures)
            {
                int face = Math.Clamp(customize.FaceType - 1, 0, BrioCharaMakeType.FaceCount - 1);
                var entries = Enumerable.Range(0, BrioCharaMakeType.FaceFeatureCount)
                    .Select(i => new ImBrio.IconSelectorEntry(1 << i, (uint)menu.FacialFeatures[face, i])).ToArray();
                entries = [.. entries, new(128, 0)];
                changed |= ImBrio.DrawIconSelector(id, entries, ref value, columns: 4, bitField: true);
            }
            else if (menu.Type is BrioCharaMakeType.MenuType.ItemSelect or BrioCharaMakeType.MenuType.MultiItemSelect)
            {
                var entries = menu.SubParams.Select((icon, i) => new ImBrio.IconSelectorEntry(i + 1, (uint)icon)).ToArray();
                changed |= ImBrio.DrawIconSelector(id, entries, ref value, columns: 6, bitField: menu.Type == BrioCharaMakeType.MenuType.MultiItemSelect);
            }
            else if (menu.Type == BrioCharaMakeType.MenuType.Numerical)
                changed |= ImGui.SliderInt("##value", ref value, 0, 100);
            else
            {
                foreach (int option in Enumerable.Range(1, Math.Max(1, menu.SubParams.Length)))
                    if (ImGui.Selectable(option.ToString(), option == value)) { value = option; changed = true; }
            }
            if (changed)
            {
                byte selected = (byte)Math.Clamp(value, 0, 255);
                switch (index) {
                    case CustomizeIndex.EyeShape: customize.RealEyeShape = selected; break;
                    case CustomizeIndex.LipStyle: customize.RealLipStyle = selected; break;
                    case CustomizeIndex.Facepaint: customize.RealFacepaint = selected; break;
                    default: customize.Data[(int)index] = selected; break;
                }
            }
        }
        finally { ImGui.EndPopup(); }
        return changed;
    }
}
