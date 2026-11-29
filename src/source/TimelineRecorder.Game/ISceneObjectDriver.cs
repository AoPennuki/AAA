#nullable enable
using System;
using System.Numerics;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Game;
public enum SceneObjectCreateResult { Started, Waiting, Rejected }

public interface ISceneObjectDriver:IDisposable
{
    string Status {get;}
    bool IsAvailable {get;}
    bool IsPaused => false;
    bool Contains(string id);
    bool CanRefreshStaticVfx(string id) => false;
    SceneVfxNativeState? ReadVfxState(string id) => null;
    bool CanLoopEndedVfx(string id) => true;
    void ForgetVfxState(string id) { }
    SceneObjectCreateResult Create(SceneObjectEntry entry,ActorBinding? caster=null,ActorBinding? target=null);
    SceneObjectCreateResult PreviewVfx(SceneObjectEntry entry, SceneObjectFrame frame, ActorBinding? caster = null, ActorBinding? target = null)
        => Create(entry, caster, target);
    bool TryApply(string id,SceneObjectFrame frame);
    bool TryRead(string id,out SceneObjectFrame frame);
    void Remove(string id);
    void Clear();
    void SetPaused(bool paused);
    void Update();
    Vector3? Anchor {get;}
}
