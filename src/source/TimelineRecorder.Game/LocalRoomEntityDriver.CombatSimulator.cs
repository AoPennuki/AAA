// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
//
// Adapted from CombatSimulator 785c115c49b5c8afe1b7e1fdd8ae2cd5f246b52e,
// Npcs/NpcSpawner.cs and Core/ClientActorSlotAllocator.cs. AAA uses its
// local allocation and generation-checked draw lifecycle.
#nullable enable
using System;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Lumina.Excel.Sheets;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class LocalRoomEntityDriver
{
    private sealed record BNpcAppearanceData(byte[]? Customize, ulong[]? Equipment, ulong MainHand, ulong OffHand);

    // Check the actual client object pool against the global table before allocating.
    private static bool[] SnapshotFreeClientActorSlots(ClientObjectManager* manager, GameObjectManager* table)
    {
        var slots = table->Objects.IndexSorted;
        int count = Math.Clamp(slots.Length - LocalCharacterSlotStart, 0, manager->BattleCharas.Length);
        var free = new bool[count];
        for (ushort i = 0; i < free.Length; i++)
            free[i] = manager->GetObjectByIndex(i) == null && slots[LocalCharacterSlotStart + i] == null;
        return free;
    }

    private BNpcAppearanceData? RefreshBNpcDrawData(Character* native, uint baseId)
    {
        var appearance = ResolveBNpcAppearance(baseId);
        native->CharacterSetup.CopyFromCharacter(native, CharacterSetupContainer.CopyFlags.None);
        if (appearance != null) ApplyBNpcAppearance(native, appearance);
        return appearance;
    }

    private BNpcAppearanceData? ResolveBNpcAppearance(uint bNpcBaseId)
    {
        if (!data.GetExcelSheet<BNpcBase>().TryGetRow(bNpcBaseId, out var bNpc)) return null;

        var model = data.GetExcelSheet<ModelChara>().GetRowOrDefault(bNpc.ModelChara.RowId);
        var modelType = model?.Type ?? (byte)0;
        var customizeRow = bNpc.BNpcCustomize.ValueNullable;
        var equipRow = bNpc.NpcEquip.ValueNullable;
        byte[]? customize = null;
        ulong[]? equipment = null;
        ulong mainHand = 0;
        ulong offHand = 0;

        // Human and DemiHuman BNpcs use both linked sheets as part of their appearance identity.
        // Monsters encode their variation in ModelChara and normally do not have these payloads.
        if (modelType is 1 or 2 && customizeRow is { } sourceCustomize)
        {
            customize =
            [
                (byte)sourceCustomize.Race.RowId, (byte)sourceCustomize.Gender,
                sourceCustomize.BodyType, sourceCustomize.Height,
                (byte)sourceCustomize.Tribe.RowId, sourceCustomize.Face,
                sourceCustomize.HairStyle, sourceCustomize.HairHighlight,
                sourceCustomize.SkinColor, sourceCustomize.EyeHeterochromia,
                sourceCustomize.HairColor, sourceCustomize.HairHighlightColor,
                sourceCustomize.FacialFeature, sourceCustomize.FacialFeatureColor,
                sourceCustomize.Eyebrows, sourceCustomize.EyeColor,
                sourceCustomize.EyeShape, sourceCustomize.Nose, sourceCustomize.Jaw,
                sourceCustomize.Mouth, sourceCustomize.LipColor, sourceCustomize.BustOrTone1,
                sourceCustomize.ExtraFeature1, sourceCustomize.ExtraFeature2OrBust,
                sourceCustomize.FacePaint, sourceCustomize.FacePaintColor,
            ];
        }

        if (modelType is 1 or 2 && equipRow is { } sourceEquip)
        {
            equipment =
            [
                PackArmor(sourceEquip.ModelHead, sourceEquip.DyeHead.RowId, sourceEquip.Dye2Head.RowId),
                PackArmor(sourceEquip.ModelBody, sourceEquip.DyeBody.RowId, sourceEquip.Dye2Body.RowId),
                PackArmor(sourceEquip.ModelHands, sourceEquip.DyeHands.RowId, sourceEquip.Dye2Hands.RowId),
                PackArmor(sourceEquip.ModelLegs, sourceEquip.DyeLegs.RowId, sourceEquip.Dye2Legs.RowId),
                PackArmor(sourceEquip.ModelFeet, sourceEquip.DyeFeet.RowId, sourceEquip.Dye2Feet.RowId),
                PackArmor(sourceEquip.ModelEars, sourceEquip.DyeEars.RowId, sourceEquip.Dye2Ears.RowId),
                PackArmor(sourceEquip.ModelNeck, sourceEquip.DyeNeck.RowId, sourceEquip.Dye2Neck.RowId),
                PackArmor(sourceEquip.ModelWrists, sourceEquip.DyeWrists.RowId, sourceEquip.Dye2Wrists.RowId),
                PackArmor(sourceEquip.ModelRightRing, sourceEquip.DyeRightRing.RowId, sourceEquip.Dye2RightRing.RowId),
                PackArmor(sourceEquip.ModelLeftRing, sourceEquip.DyeLeftRing.RowId, sourceEquip.Dye2LeftRing.RowId),
            ];
            mainHand = PackWeapon(
                sourceEquip.ModelMainHand,
                sourceEquip.DyeMainHand.RowId,
                sourceEquip.Dye2MainHand.RowId);
            offHand = PackWeapon(
                sourceEquip.ModelOffHand,
                sourceEquip.DyeOffHand.RowId,
                sourceEquip.Dye2OffHand.RowId);
        }

        return new BNpcAppearanceData(customize, equipment, mainHand, offHand);
    }

    private static void ApplyBNpcAppearance(Character* character, BNpcAppearanceData appearance)
    {
        if (appearance.Customize is { Length: 26 } customize)
            customize.AsSpan().CopyTo(character->DrawData.CustomizeData.Data);

        if (appearance.Equipment is { Length: 10 } equipment)
        {
            var target = character->DrawData.EquipmentModelIds;
            for (var index = 0; index < target.Length && index < equipment.Length; index++)
                target[index].Value = equipment[index];
        }
    }

    private void LoadPendingWeapons(Character* native, BNpcAppearanceData appearance)
    {
        if (appearance.Equipment == null || DrawDataContainer.MemberFunctionPointers.LoadWeapon == null) return;
        try
        {
            ulong mainHand = appearance.MainHand;
            ulong offHand = appearance.OffHand;
            native->DrawData.LoadWeapon(DrawDataContainer.WeaponSlot.MainHand, *(WeaponModelId*)&mainHand, 0, 0, 0, 0, false);
            native->DrawData.LoadWeapon(DrawDataContainer.WeaponSlot.OffHand, *(WeaponModelId*)&offHand, 0, 0, 0, 0, false);
        }
        catch (Exception error)
        {
            log.Warning(error, "Could not load the local NPC's appearance weapons.");
        }
    }

    private static ulong PackArmor(ulong model, uint stain1, uint stain2)
        => model | ((ulong)stain1 << 24) | ((ulong)stain2 << 32);

    private static ulong PackWeapon(ulong model, uint stain1, uint stain2)
    {
        // ENpcBase uses 0xFFFFFFFF as "defer to NpcEquip / no direct weapon". Passing it to
        // LoadWeapon produces the invalid w65535/b65535 resource paths seen in Penumbra logs.
        if (model is uint.MaxValue or ulong.MaxValue)
            return 0;
        return model | ((ulong)stain1 << 48) | ((ulong)stain2 << 56);
    }
}
