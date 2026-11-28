// Brio ActorAppearance data declaration; partial split for the exact NPC mappings.
namespace Brio.Game.Actor.Appearance;
public partial struct ActorAppearance()
{
    public int ModelCharaId;
    public ushort Facewear;
    public ActorWeapons Weapons = new();
    public ActorEquipment Equipment = new();
    public ActorCustomize Customize = new();
    public ActorRuntimeOptions Runtime = new();
    public ActorExtendedAppearance ExtendedAppearance = new();

}
