// Extracted from Brio 0.8.0.12 CustomizeEditor.DrawRaceSelector (GPL-3.0).
// Only made static and supplied the original width calculation in this host.
using System;
using Brio.Game.Actor.Appearance;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
namespace Brio.UI.Controls.Editors;
public static class BrioCustomizeParameters
{
    private static float MaxItemWidth => ImGui.GetContentRegionAvail().X - 10;
    public static bool DrawRaceSelector(ref ActorCustomize customize)
    {
        bool madeChange = false;

        float width = MaxItemWidth / 2f;

        var racePreview = Enum.GetName(customize.Race) ?? "Unknown";
        ImGui.SetNextItemWidth(width);
        using(var raceDrop = ImRaii.Combo("###race_combo", racePreview))
        {
            if(raceDrop.Success)
            {
                var races = Enum.GetNames<Races>();
                foreach(var raceName in races)
                {
                    if(ImGui.Selectable(raceName, raceName == racePreview))
                    {
                        var newRace = Enum.Parse<Races>(raceName);
                        customize.Race = newRace;
                        madeChange |= true;
                    }
                }
            }
        }

        ImGui.SameLine();

        var existingTribe = customize.Tribe;
        var tribePreview = Enum.GetName(existingTribe) ?? "Unknown";
        ImGui.SetNextItemWidth(width);
        using(var tribeDrop = ImRaii.Combo("###tribe_combo", tribePreview))
        {
            if(tribeDrop.Success)
            {
                var tribes = customize.Race.GetValidTribes();
                foreach(var tribe in tribes)
                {
                    if(ImGui.Selectable(tribe.ToString(), tribe == existingTribe))
                    {
                        customize.Tribe = tribe;
                        madeChange |= true;
                    }
                }
            }
        }

        var existingGender = customize.Gender;
        var genderPreview = Enum.GetName(existingGender) ?? "Unknown";
        ImGui.SetNextItemWidth(width);
        using(var genderDrop = ImRaii.Combo("###gender_combo", genderPreview))
        {
            if(genderDrop.Success)
            {
                var genders = customize.Race.GetAllowedGenders();
                foreach(var gender in genders)
                {
                    if(ImGui.Selectable(gender.ToString(), gender == existingGender))
                    {
                        customize.Gender = gender;
                        madeChange |= true;
                    }
                }
            }
        }

        ImGui.SameLine();

        var existingType = customize.BodyType;
        var typePreview = Enum.GetName(existingType) ?? "Unknown";
        ImGui.SetNextItemWidth(width);
        using(var typeDrop = ImRaii.Combo("###type_combo", typePreview))
        {
            if(typeDrop.Success)
            {
                var types = customize.Tribe.GetAllowedBodyTypes(existingGender);
                foreach(var bodyType in types)
                {
                    if(ImGui.Selectable(bodyType.ToString(), bodyType == existingType))
                    {
                        customize.BodyType = bodyType;
                        madeChange |= true;
                    }
                }
            }
        }

        return madeChange;
    }
}
