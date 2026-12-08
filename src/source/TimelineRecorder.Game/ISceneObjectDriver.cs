#nullable enable
using System;
using System.Collections.Generic;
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
    string? ReadPlacementStatus(string id) => null;
    bool CanRefreshStaticVfx(string id) => false;
    bool? IsMirrorVfxAssetAvailable(string path) => null;
    SceneVfxNativeState? ReadVfxState(string id) => null;
    bool CanLoopEndedVfx(string id) => true;
    void ForgetVfxState(string id) { }
    SceneObjectCreateResult Create(SceneObjectEntry entry,ActorBinding? caster=null,ActorBinding? target=null);
    SceneObjectCreateResult PreviewVfx(SceneObjectEntry entry, SceneObjectFrame frame, ActorBinding? caster = null, ActorBinding? target = null)
        => Create(entry, caster, target);
    SceneObjectCreateResult CreateRoomDutyVfx(SceneObjectEntry entry) => PreviewVfx(entry, entry.Initial);
    bool TryApply(string id,SceneObjectFrame frame);
    bool TryRead(string id,out SceneObjectFrame frame);
    IReadOnlyList<SceneObjectPart> GetParts(string id) => [];
    IReadOnlyList<ScenePartPlacement> GetPartPlacements(string id, string? partId = null) => [];
    void ApplyParts(string id, IReadOnlyDictionary<string, SceneObjectFrame> frames) { }
    void Remove(string id);
    void Clear();
    void SetPaused(bool paused);
    void Update();
    Vector3? Anchor {get;}
}
