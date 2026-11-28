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
    private sealed record Instance(string Id, ActorLifetime Caster, ActorLifetime Target, string Key, float Time, string Path);
    private readonly List<Instance> owned = [];
    private string? requestedEffect;

    public string Status => requestedEffect is { } id && scene.ReadVfxState(id) is { } native
        ? native.Description : scene.Status;
    public bool IsGPosing => client.IsGPosing;

    public bool TryPlay(ActorBinding binding, ActorVfxEventKeyframe frame) => Play(binding, frame, preview: false);
    public bool TryPreview(ActorBinding binding, ActorVfxEventKeyframe frame) => Play(binding, frame, preview: true);
    private bool Play(ActorBinding binding, ActorVfxEventKeyframe frame, bool preview)
    {
        var target = frame.TargetMode == ActorVfxTargetMode.CurrentTarget && targets.Target is { } current
            ? ActorResolver.Snapshot(current) : binding;
        return Play(binding, target, frame, preview);
    }

    private bool Play(ActorBinding binding, ActorBinding target, ActorVfxEventKeyframe frame, bool preview)
    {
        RemoveOwned(effect => !scene.Contains(effect.Id), removeFromScene: false);
        var casterId = ActorLifetime.From(binding);
        var targetId = ActorLifetime.From(target);
        if (preview && owned.Exists(e => e.Caster == casterId && e.Target == targetId && e.Key == frame.Id &&
            e.Time == frame.Time && e.Path == frame.ResourcePath)) return true;
        var entry = new SceneObjectEntry { Kind = SceneObjectKind.ActorVfx, Path = frame.ResourcePath, Name = frame.ResourcePath };
        var result = scene.Create(entry, binding, target);
        requestedEffect = result == SceneObjectCreateResult.Started ? entry.Id : null;
        if (result != SceneObjectCreateResult.Started) return false;
        owned.Add(new(entry.Id, casterId, targetId, frame.Id, frame.Time, frame.ResourcePath));
        return true;
    }

    public void ReleaseEvents(ActorBinding caster, float? afterTime = null)
    {
        var actor = ActorLifetime.From(caster);
        RemoveOwned(e => e.Caster == actor && (!afterTime.HasValue || e.Time > afterTime.Value));
    }

    public void ReleaseBinding(ActorBinding binding)
    {
        var actor = ActorLifetime.From(binding);
        RemoveOwned(e => e.Caster == actor || e.Target == actor);
    }

    private void RemoveOwned(Predicate<Instance> matches, bool removeFromScene = true)
    {
        owned.RemoveAll(effect =>
        {
            if (!matches(effect)) return false;
            if (removeFromScene) scene.Remove(effect.Id);
            else scene.ForgetVfxState(effect.Id);
            return true;
        });
    }

    public void Reset() => RemoveOwned(_ => true);
    public void Dispose() => Reset();
}
