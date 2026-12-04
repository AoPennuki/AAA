#nullable enable
using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public sealed class OwnedActorVfxDriver(ISceneObjectDriver scene, IClientState client, ITargetManager targets) : IActorVfxDriver
{
    internal readonly record struct ActorLifetime(ushort Index, ulong GameObjectId, uint EntityId, uint DataId, string Name, string Kind)
    {
        public static ActorLifetime From(ActorBinding actor)
        {
            bool named = !ActorResolver.IsLiveId(actor.GameObjectId);
            return new(actor.ObjectIndex, actor.GameObjectId, actor.EntityId, actor.DataId,
                named ? actor.Name : "", named ? actor.ObjectKind : "");
        }
    }
    internal readonly record struct LocalEffectChange(string Instance, ActorLifetime Caster, ActorBinding? OtherTarget,
        string Path, uint DisplayId, bool Started, bool Native = false);

    private sealed record Instance(string Id, ActorLifetime Caster, ActorLifetime Target, string Key, float Time, string Path,
        uint DisplayId, bool Mirror, ActorBinding? OtherTarget);
    private readonly List<Instance> owned = [];
    internal event Action<LocalEffectChange>? LocalEffectChanged;
    private string? requestedEffect;
    private string requestedStatus = "";

    public string Status => requestedEffect is { } id && scene.ReadVfxState(id) is { } native
        ? native.Description : requestedStatus;
    public bool IsGPosing => client.IsGPosing;

    public bool TryPlay(ActorBinding binding, ActorVfxEventKeyframe frame) => Play(binding, frame, preview: false);
    public bool TryPlayManual(ActorBinding binding, ActorVfxEventKeyframe frame) => Play(binding, frame, preview: false, manual: true);
    public bool TryPreview(ActorBinding binding, ActorVfxEventKeyframe frame) => Play(binding, frame, preview: true);
    public bool TryPlayMirror(ActorBinding caster, ActorBinding target, ActorVfxEventKeyframe frame) =>
        Play(caster, target, frame, preview: true, mirror: true);

    private bool Play(ActorBinding binding, ActorVfxEventKeyframe frame, bool preview, bool manual = false)
    {
        var target = frame.TargetMode == ActorVfxTargetMode.CurrentTarget && targets.Target is { } current
            ? ActorResolver.Snapshot(current) : binding;
        return Play(binding, target, frame, preview, manual: manual);
    }

    private bool Play(ActorBinding binding, ActorBinding target, ActorVfxEventKeyframe frame, bool preview, bool mirror = false, bool manual = false)
    {
        RemoveOwned(effect => !scene.Contains(effect.Id), removeFromScene: false);
        var casterId = ActorLifetime.From(binding);
        var targetId = ActorLifetime.From(target);
        if (preview && owned.Find(e => e.Mirror == mirror && e.Caster == casterId && e.Target == targetId && e.Key == frame.Id &&
            e.Time == frame.Time && e.Path == frame.ResourcePath) is { } previous)
        {
            if (mirror || scene.ReadVfxState(previous.Id)?.Stage is not (SceneVfxStage.Ended or SceneVfxStage.Lost)) return true;
            RemoveOwned(effect => effect.Id == previous.Id);
        }
        var entry = new SceneObjectEntry { Kind = SceneObjectKind.ActorVfx, Path = frame.ResourcePath, Name = frame.ResourcePath };
        var result = manual || mirror
            ? scene.PreviewVfx(entry, entry.Initial, binding, target)
            : scene.Create(entry, binding, target);
        if (!mirror)
        {
            requestedEffect = result == SceneObjectCreateResult.Started ? entry.Id : null;
            requestedStatus = scene.Status;
        }
        if (result != SceneObjectCreateResult.Started) return false;
        var effect = new Instance(entry.Id, casterId, targetId, frame.Id, frame.Time, frame.ResourcePath, frame.DisplayId,
            mirror, !mirror && casterId != targetId ? target : null);
        owned.Add(effect);
        if (!mirror)
            LocalEffectChanged?.Invoke(Started(effect));
        return true;
    }

    public void ReleaseEvents(ActorBinding caster, float? afterTime = null)
    {
        var actor = ActorLifetime.From(caster);
        RemoveOwned(e => !e.Mirror && e.Caster == actor && (!afterTime.HasValue || e.Time > afterTime.Value));
    }

    public void ReleaseMirrorEvent(ActorBinding caster, string instance)
    {
        var owner = ActorLifetime.From(caster);
        RemoveOwned(effect => effect.Mirror && effect.Caster == owner && effect.Key == instance);
    }

    internal bool HasMirrorEvent(ActorBinding caster, string instance)
    {
        var owner = ActorLifetime.From(caster);
        return owned.Exists(effect => effect.Mirror && effect.Caster == owner && effect.Key == instance && scene.Contains(effect.Id));
    }

    public void ReleaseMirrorEvents(ActorBinding caster)
    {
        var owner = ActorLifetime.From(caster);
        RemoveOwned(effect => effect.Mirror && effect.Caster == owner);
    }

    public void ReleaseBinding(ActorBinding binding)
    {
        var actor = ActorLifetime.From(binding);
        RemoveOwned(e => e.Caster == actor || e.Target == actor);
    }

    internal void PollLocalEffects(ActorLifetime caster) =>
        RemoveOwned(effect => !effect.Mirror && effect.Caster == caster && !scene.Contains(effect.Id), removeFromScene: false);

    internal Func<ActorBinding, NativeActorVfxCapture.Watch?>? NativeObserver { private get; set; }
    internal Func<nint, ActorBinding?>? NativeTargetLookup { private get; set; }

    internal NativeActorVfxCapture.Watch? ObserveNativeActor(ActorBinding actor) =>
        NativeObserver != null ? NativeObserver(actor) : (scene as BrioSceneObjectDriver)?.ObserveNativeActorVfx(actor);

    internal void PollNativeEffects(ActorLifetime caster, NativeActorVfxCapture.Watch watch)
    {
        foreach (var observation in watch.Drain())
        {
            ActorBinding? target = null;
            if (observation.Started && observation.Target != 0)
            {
                target = NativeTargetLookup?.Invoke(observation.Target) ??
                    (scene as BrioSceneObjectDriver)?.FindNativeEffectTarget(observation.Target);
                if (target == null) continue;
            }
            LocalEffectChanged?.Invoke(new(observation.Instance, caster, target, observation.Path, 0, observation.Started, Native: true));
        }
    }

    internal void ReadLocalEffects(ActorLifetime caster, Action<LocalEffectChange> observe)
    {
        foreach (var effect in owned)
            if (!effect.Mirror && effect.Caster == caster && scene.Contains(effect.Id)) observe(Started(effect));
    }

    private static LocalEffectChange Started(Instance effect) =>
        new(effect.Id, effect.Caster, effect.OtherTarget, effect.Path, effect.DisplayId, Started: true);

    private void RemoveOwned(Predicate<Instance> matches, bool removeFromScene = true)
    {
        var observe = LocalEffectChanged;
        List<Instance>? ended = null;
        owned.RemoveAll(effect =>
        {
            if (!matches(effect)) return false;
            if (effect.Id == requestedEffect)
            {
                requestedStatus = removeFromScene ? "已停止角色特效" : scene.ReadVfxState(effect.Id)?.Description ?? "角色特效实例已结束";
                requestedEffect = null;
            }
            if (removeFromScene) scene.Remove(effect.Id);
            else scene.ForgetVfxState(effect.Id);
            if (!effect.Mirror && observe != null) (ended ??= []).Add(effect);
            return true;
        });
        if (ended != null)
            foreach (var effect in ended)
                observe!(new(effect.Id, effect.Caster, null, effect.Path, effect.DisplayId, Started: false));
    }

    public void ReleaseLocalEvents() => RemoveOwned(effect => !effect.Mirror);
    public void Reset() => RemoveOwned(_ => true);
    public void Dispose() => Reset();
}
