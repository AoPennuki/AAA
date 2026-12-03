// Extracted unchanged from Brio GameObjectExtensions naming methods.
using Brio.Core;
using Dalamud.Game.ClientState.Objects.Types;
using StructsObject=FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
namespace Brio.Game.Actor.Extensions;
public static class SpawnObjectNames
{
    public unsafe static void SetName(this ref StructsObject gameObject, string name)
    {
        for(int x = 0; x < name.Length; x++)
        {
            gameObject.Name[x] = (byte)name[x];
        }
        gameObject.Name[name.Length] = 0;
    }

    public unsafe static void SetName(this IGameObject gameObject, string name) => ((StructsObject*)gameObject.Address)->SetName(name);

    public unsafe static void CalculateAndSetName(this ref StructsObject character, int index) => character.SetName(index.ToBrioName());

}
