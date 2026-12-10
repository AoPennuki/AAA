using System;
using Brio.Game.Actor.Appearance;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Game;
public readonly record struct ActorWeaponVisibility(bool MainHidden,bool OffHidden,bool PropHidden,bool GlobalHidden);
public readonly record struct ActorModelReadback(int Id, nint Renderer);
public interface IActorAppearanceDriver : IDisposable
{
	bool IsModelAvailable(ActorBinding binding) => true;
    ActorModelReadback? ReadReadyModel(ActorBinding binding) => null;
	string Status {get;}
	bool TrySetVisible(ActorBinding binding,bool visible)=>false;
	bool TrySetWeaponsVisible(ActorBinding binding,bool? main,bool? off)=>false;
    bool TryReadWeaponVisibility(ActorBinding binding,out ActorWeaponVisibility state){state=default;return false;}
    bool TryApplyCopiedWeaponVisibility(ActorBinding binding,ActorWeaponVisibility state)=>false;
	bool IsRedrawing(ActorBinding binding);
	event Action<ActorBinding>? ModelRedrawn;
	bool TryRead(ActorBinding binding,out ActorAppearance appearance);
	bool TryReadDataPath(ActorBinding binding,out ActorDataPath value){value=default;return false;}
	bool TryReadBaseDataPath(ActorBinding binding,out ActorDataPath value)=>TryReadDataPath(binding,out value);
	bool TryApplyDataPath(ActorBinding binding,ActorDataPath value)=>false;
	bool TryReadShaders(ActorBinding binding,out ModelShaderOverride shaders){shaders=new();return false;}
	bool TryReadBaseShaders(ActorBinding binding,out ModelShaderOverride shaders)=>TryReadShaders(binding,out shaders);
	bool TryApplyShaders(ActorBinding binding,ModelShaderOverride shaders)=>false;
	bool TryReadBaseAppearance(ActorBinding binding,out ActorAppearance appearance)=>TryRead(binding,out appearance);
	bool TryApply(ActorBinding binding,ActorAppearance appearance,AppearanceImportOptions options,bool temporary=false);
	void Reset(ActorBinding binding,bool temporaryOnly=false);
	void ResetAll(bool temporaryOnly=false);
	void Update();
}
