#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace Aaa.MapAdditionalContent;

/// <summary>Local Solution Nine visual preview. Owns its instances independently of the timeline and hide tool.</summary>
internal sealed class X6t1DisasterPreview(
    IDataManager data, BrioSceneObjectDriver objects, IPluginLog log, Action shown)
{
    internal enum State { Unavailable, Ready, Preparing, Shown, NoNearbyScenery, Failed }
    internal sealed record View(long Generation, State Status, int Models = 0, int Effects = 0, int RunningEffects = 0);
    private sealed record Request(long Generation, bool Load);
    private const int BatchSize = 4;
    private const int ModelLimit = 32;
    private const int EffectLimit = 12;
    private const float Range = 140f;
    private const float HeightRange = 18f;
    private const int LoadTimeoutMs = 12_000;
    private readonly List<SceneObjectEntry> owned = [];
    private LoadedMapLayers.Scene? scene;
    private LoadedMapLayers.Identity? layout;
    private Task<X6t1DisasterScene.Manifest>? manifest;
    private Request? request;
    private SceneObjectEntry[] planned = [];
    private int created;
    private long generation;
    private long deadline;
    private long nextEligibilityCheck;
    private bool preparing;
    private bool published;
    private bool showing;
    private bool? clientVerified;
    private View current = new(0, State.Unavailable);

    internal View Current => Volatile.Read(ref current);

    internal void Choose(View view, bool load) =>
        Interlocked.Exchange(ref request, new(view.Generation, load));

    internal unsafe void Advance(LoadedMapLayers.Scene? active)
    {
        if (!Cn758AdditionalContentAttachment.EnabledInBuild) return;
        var next = Interlocked.Exchange(ref request, null);
        if (scene != active)
        {
            scene = active;
            Clear();
            layout = null;
            nextEligibilityCheck = 0;
            generation++;
            Publish(State.Unavailable);
            next = null;
        }

        if (next is { Load: false } && next.Generation == generation)
        {
            Clear();
            Publish(layout != null ? State.Ready : State.Unavailable);
            return;
        }

        if (active is not { Territory: 1186, GPose: false }) return;

        if (layout != null && (!LoadedMapLayers.IsCurrent(layout) ||
            !Cn758AdditionalContentAttachment.TryGetEffectiveFilter((LayoutManager*)layout.Layout, out uint currentFilter) ||
            currentFilter != X6t1DisasterScene.CityFilter))
        {
            Clear();
            layout = null;
            ++generation;
            Publish(State.Unavailable);
            next = null;
        }

        bool choose = next is { Load: true } && next.Generation == generation;
        if (layout == null)
        {
            long now = Environment.TickCount64;
            if (now < nextEligibilityCheck) return;
            nextEligibilityCheck = now + 1000;
            if (sizeof(Transform) != 0x30 || typeof(LayoutManager).Module.ModuleVersionId !=
                Aaa.MapStageP1.Cn758ClientAbi.SdkMvid) return;
            var resource = LoadedMapLayers.ActiveResource(X6t1DisasterScene.Resource, out var owner);
            if (owner == null || !string.Equals(resource, X6t1DisasterScene.Resource, StringComparison.OrdinalIgnoreCase) ||
                !Cn758AdditionalContentAttachment.TryGetEffectiveFilter((LayoutManager*)owner.Layout, out uint filter) ||
                filter != X6t1DisasterScene.CityFilter) return;
            layout = owner;
            Publish(State.Ready);
        }

        if (choose && !preparing)
        {
            clientVerified ??= Aaa.MapStageP1.Cn758ClientAbi.CheckClientModule(1) != 0;
            if (clientVerified != true || !objects.IsAvailable)
            {
                Publish(State.Failed);
                return;
            }
            if (showing) Clear();
            manifest ??= Task.Run(() => X6t1DisasterScene.Read(path =>
                data.GetFile(path)?.Data ?? throw new FileNotFoundException(path)));
            deadline = Environment.TickCount64 + LoadTimeoutMs;
            preparing = true;
            Publish(State.Preparing);
        }

        if (preparing) Prepare(active.Value);
        else if (showing && owned.All(entry => entry.Kind != SceneObjectKind.Model || !objects.Contains(entry.Id)))
            Fail("all preview models were released by the scene");
    }

    private void Prepare(LoadedMapLayers.Scene active)
    {
        if (!published && Environment.TickCount64 >= deadline) { Fail("resource preparation timeout"); return; }
        if (manifest is not { IsCompleted: true }) return;
        if (!manifest.IsCompletedSuccessfully) { Fail(manifest.Exception?.GetBaseException().Message ?? "manifest canceled"); return; }

        if (planned.Length == 0)
        {
            if (objects.Anchor is not { } origin ||
                LoadedMapLayers.Read(active, generation, out var owner, X6t1DisasterScene.Resource) is not { } snapshot ||
                owner == null || layout?.Matches(owner) != true)
                return;
            var asset = manifest.Result;
            planned = CreatePlan(asset, origin, (key, layerKey) => snapshot.Layers.Any(layer =>
                layer.Key == layerKey && layer.Group == key.Group &&
                layer.Entries.Any(instance => instance.InstanceId == key.Instance)));
            if (planned.Length == 0)
            {
                Clear();
                Publish(State.NoNearbyScenery);
                return;
            }
            log.Information("AAA x6t1 Stage B preparing {Models} nearby absent model placements and {Effects} VFX near {Position}.",
                planned.Count(entry => entry.Kind == SceneObjectKind.Model),
                planned.Count(entry => entry.Kind == SceneObjectKind.StaticVfx), origin);
        }

        for (int submitted = 0; created < planned.Length && submitted < BatchSize; submitted++)
        {
            var entry = planned[created];
            var result = objects.PrepareMapScenery(entry);
            if (result != SceneObjectCreateResult.Started)
            {
                if (!entry.IsVfx)
                {
                    Fail($"creation failed for {entry.Path}: {objects.Status}");
                    return;
                }
                log.Debug("AAA x6t1 skipped an unavailable effect {Path}: {Status}", entry.Path, objects.Status);
                created++;
                continue;
            }
            owned.Add(entry);
            created++;
        }
        if (created != planned.Length) return;
        if (!published)
        {
            if (owned.Any(entry => !entry.IsVfx && !objects.Contains(entry.Id)))
            { Fail("a model was released during preparation"); return; }
            if (owned.Any(entry => !entry.IsVfx && !objects.IsMapModelReady(entry.Id))) return;
            foreach (var entry in owned)
            {
                var output = entry.Initial.Clone();
                output.Visible = true;
                if (!objects.TryApply(entry.Id, output) && !entry.IsVfx)
                { Fail($"unable to reveal {entry.Path}"); return; }
            }
            published = true;
            deadline = Environment.TickCount64 + 5500;
            shown();
        }

        var models = owned.Where(entry => entry.Kind == SceneObjectKind.Model).ToArray();
        if (models.Any(entry => !objects.TryRead(entry.Id, out var read) || !read.Visible))
        {
            Fail("model visibility readback was not confirmed");
            return;
        }
        int effects = owned.Count - models.Length;
        int running = owned.Count(entry => entry.IsVfx && objects.ReadVfxState(entry.Id)?.Stage == SceneVfxStage.Running);
        if (effects > 0 && running == 0 && Environment.TickCount64 < deadline) return;
        if (effects > 0 && running == 0)
            foreach (var entry in owned.Where(entry => entry.IsVfx))
                objects.Remove(entry.Id);
        preparing = false;
        showing = true;
        Publish(State.Shown, models.Length, effects, running);
        log.Information("AAA x6t1 Stage B native readback: {Models} newly created visible models, {Running}/{Effects} VFX running. Visual confirmation pending.",
            models.Length, running, effects);
    }

    internal static SceneObjectEntry[] CreatePlan(X6t1DisasterScene.Manifest asset, Vector3 origin,
        Func<InstanceKey, ushort, bool> alreadyPresent)
    {
        var nativePlacements = asset.CityOnly.Concat(asset.Shared).SelectMany(layer => layer.Placements)
            .ToLookup(entry => entry.Resource, StringComparer.OrdinalIgnoreCase);
        var candidates = asset.Additional
            .Where(layer => layer.Name.StartsWith("QIC_", StringComparison.Ordinal))
            .SelectMany(layer => layer.Placements.Select(entry => (Layer: layer, Entry: entry)))
            .Where(item => item.Entry.Type is 1 or 4)
            .Where(item =>
            {
                var offset = item.Entry.Transform.Position - origin;
                var rotation = item.Entry.Transform.Rotation;
                var scale = item.Entry.Transform.Scale;
                return Math.Abs(offset.Y) <= HeightRange && offset.LengthSquared() <= Range * Range &&
                    // Y-only authored rotations avoid assuming order for multi-axis asset rotations.
                    Math.Abs(rotation.X) < .00001f && Math.Abs(rotation.Z) < .00001f &&
                    scale.X > 0 && scale.Y > 0 && scale.Z > 0 &&
                    !alreadyPresent(item.Entry.Key, item.Layer.Key) &&
                    !nativePlacements[item.Entry.Resource].Any(native =>
                        Vector3.DistanceSquared(native.Transform.Position, item.Entry.Transform.Position) < .0004f &&
                        native.Transform.Rotation == rotation && native.Transform.Scale == scale);
            })
            .OrderBy(item => Vector3.DistanceSquared(item.Entry.Transform.Position, origin)).ToArray();
        var models = candidates.Where(item => item.Entry.Type == 1).Take(ModelLimit).ToArray();
        if (models.Length == 0) return [];
        return models.Concat(candidates.Where(item => item.Entry.Type == 4).Take(EffectLimit)).Select(item =>
        {
            var entry = item.Entry;
            var frame = new SceneObjectFrame { Visible = false };
            var world = frame.Value;
            world.Position = entry.Transform.Position;
            world.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, entry.Transform.Rotation.Y);
            world.Scale = entry.Transform.Scale;
            frame.Value = world;
            return new SceneObjectEntry
            {
                Name = item.Layer.Name,
                Path = entry.Resource,
                Kind = entry.Type == 1 ? SceneObjectKind.Model : SceneObjectKind.StaticVfx,
                Initial = frame
            };
        }).ToArray();
    }

    internal void Clear()
    {
        foreach (var entry in owned) objects.Remove(entry.Id);
        owned.Clear();
        planned = [];
        created = 0;
        preparing = published = showing = false;
    }

    internal void Fail(string reason)
    {
        log.Warning("AAA x6t1 Stage B rolled back: {Reason}", reason);
        Clear();
        Publish(State.Failed);
    }

    private void Publish(State status, int models = 0, int effects = 0, int running = 0) =>
        Volatile.Write(ref current, new(generation, status, models, effects, running));
}

