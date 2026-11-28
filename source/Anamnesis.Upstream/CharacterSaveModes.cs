// Extracted from Anamnesis Files/CharacterFile.cs SaveModes (MIT).
using System;
namespace Anamnesis.Files;
[Flags]
public enum SaveModes
{
    None = 0,
    EquipmentGear = 1,
    EquipmentAccessories = 2,
    EquipmentWeapons = 4,
    AppearanceHair = 8,
    AppearanceFace = 16,
    AppearanceBody = 32,
    AppearanceExtended = 64,
    EquipmentSlot = 128,
    Equipment = EquipmentGear | EquipmentAccessories,
    Appearance = AppearanceHair | AppearanceFace | AppearanceBody | AppearanceExtended,
    All = EquipmentGear | EquipmentAccessories | EquipmentWeapons | AppearanceHair | AppearanceFace | AppearanceBody | AppearanceExtended,
}
