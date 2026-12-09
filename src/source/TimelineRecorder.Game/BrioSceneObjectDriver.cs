// Owns original Brio world objects and VFXEditor-observed native VFX instances.
#nullable enable
using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Brio.Core;
using Brio.Game.Core;
using Brio.Game.WorldObjects;
using Brio.Game.WorldObjects.Objects;
using Brio.Game.VFX.Intertop;
using Dalamud.Plugin.Services;
using TimelineRecorder.Timeline;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using NativeGameObject=FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace TimelineRecorder.Game;
public unsafe sealed partial class BrioSceneObjectDriver:ISceneObjectDriver
{
    private const int AssemblyPartsPerUpdate = 24;
    private static readonly long AssemblyCreationTicks = Math.Max(1, Stopwatch.Frequency / 500);

    private sealed class Owned
    {public string Id="";public IWorldObject? World;public SceneLightInstance? Light;public nint Actor;public string Path="";public SceneObjectFrame Last=new();public bool AppliedTransform;
        public nint Resource;public float AppliedSpeed=float.NaN;
        public SceneVfxPlaybackState? Playback;
        public SceneVfxNativeState? NativeState;
        public IReadOnlyDictionary<string, SceneObjectFrame>? PendingPartFrames;
        public string? AssemblyName, AssemblyError;
        public bool PreviewWhilePaused;
        public bool RoomDutyVfx;
        public int? LoggedPreviewStages;
        public nint Caster, Target;
        public MaterialPauseSwap? MaterialSwap;
        public string? MaterialPauseError;
        public IReadOnlyDictionary<string, SceneObjectFrame>? MaterialPartFrames;
        public bool MaterialPaused;
        public nint Address=>World?.Address??Light?.Address??Actor;}
    private readonly Dictionary<string,Owned> objects=new(StringComparer.Ordinal);
    private readonly Dictionary<string, SceneVfxNativeState> removedEffects = new(StringComparer.Ordinal);
    private readonly object gate=new();
    private readonly Dictionary<string, bool> checkedMirrorVfxAssets = new(StringComparer.Ordinal);
    private readonly IClientState client;private readonly IObjectTable table;private readonly ISigScanner scanner;private readonly IGameInteropProvider interop;private readonly IPluginLog log;
    private VFXService? vfx;private SGLService? sgl;private bool effectsFailed,sglFailed,disposed,paused,nativeCaptureFailed;
    public string Status {get;private set;}="";
    public bool IsAvailable=>!disposed&&(client.IsLoggedIn||client.IsGPosing)&&table.LocalPlayer!=null;
    internal Func<bool>? CanReadDetachedDutyScene { private get; set; }
    public Vector3? Anchor=>table.LocalPlayer?.Position;
    public BrioSceneObjectDriver(IClientState client,IObjectTable table,ISigScanner scanner,IGameInteropProvider interop,IPluginLog log)
    {this.client=client;this.table=table;this.scanner=scanner;this.interop=interop;this.log=log;SceneObjectLog.Log=log;}
    private bool Initialize(bool effects)
    {
        if (vfx == null)
        {
            vfx = new(scanner, interop, log);
            vfx.NativeRemoved += Removed;
        }
        if (!effects) return true;
        if (effectsFailed) return false;
        try
        {
            vfx.InitializeEffects();
            return true;
        }
        catch(Exception ex){effectsFailed=true;Status="特效接口未就绪："+ex.Message;log.Warning(ex,"VFX initialization failed");return false;}
    }

    internal NativeActorVfxCapture.Watch? ObserveNativeActorVfx(ActorBinding binding)
    {
        if (disposed || nativeCaptureFailed || !IsAvailable ||
            ActorResolver.Resolve(binding, table) is not { Address: not 0 } actor || !Initialize(effects: true)) return null;
        try { return vfx!.ObserveActor(actor.Address); }
        catch (Exception error)
        {
            nativeCaptureFailed = true;
            log.Warning(error, "Native actor VFX observation could not start");
            return null;
        }
    }

    internal NativeMirrorAnimationVfx.Match MatchMirrorAnimationVfx(NativeMirrorAnimationVfx.Owner owner,
        string asset, long sourceTimeMs)
    {
        if (vfx is not { } service) return NativeMirrorAnimationVfx.Match.NoMatch;
        return service.MirrorAnimationVfx.MatchEffect(owner, asset, sourceTimeMs, handle =>
        {
            var native = (VfxData*)handle;
            var resource = native->VfxResourceInstance;
            return resource != null && resource->Owner == native && LoadState(resource) == 7 &&
                service.IsActiveResource(resource);
        });
    }

    internal void ForgetMirrorAnimationVfx(NativeMirrorAnimationVfx.Owner owner) => vfx?.MirrorAnimationVfx.Forget(owner);

    internal IDisposable? ObserveMirrorAnimationVfx(ActorBinding binding, long rendererRevision, long sourceTimeMs)
    {
        if (disposed || nativeCaptureFailed || !IsAvailable ||
            NativeRoomObjectIdentity.ResolveSlot(table, binding) is not { Address: not 0 } actor ||
            !Initialize(effects: true)) return null;
        try
        {
            vfx!.InitializeActorObservation();
            return vfx.MirrorAnimationVfx.Observe(new(actor.Address, binding.LocalEntityGeneration, rendererRevision), sourceTimeMs);
        }
        catch (Exception error)
        {
            nativeCaptureFailed = true;
            log.Warning(error, "Native mirror animation effect observation could not start");
            return null;
        }
    }

    internal ActorBinding? FindNativeEffectTarget(nint address)
    {
        if (address == 0) return null;
        var actor = table.FirstOrDefault(entry => entry.Address == address);
        return actor != null ? ActorResolver.Snapshot(actor) : null;
    }
    public bool? IsMirrorVfxAssetAvailable(string path)
    {
        if (global::Brio.Resources.GameDataProvider.Instance is not { } data) return null;
        if (checkedMirrorVfxAssets.TryGetValue(path, out bool exists)) return exists;
        exists = data.FileExists(path);
        if (checkedMirrorVfxAssets.Count >= 512) checkedMirrorVfxAssets.Clear();
        checkedMirrorVfxAssets.Add(path, exists);
        if (!exists) log.Information("Mirror VFX skipped. No local AVFX resource: {Path}", path);
        return exists;
    }

    public bool Contains(string id){lock(gate)return objects.ContainsKey(id);}
    public string? ReadPlacementStatus(string id)
    {
        lock (gate) return objects.TryGetValue(id, out var owned) ? PlacementStatus(owned) : null;
    }

    private static string? PlacementStatus(Owned owned)
    {
        if (owned.AssemblyError != null) return owned.AssemblyError;
        if (owned.World is WorldModelAssembly group)
            return group.ReadyParts == group.TotalParts ? "组合资源已就绪" : $"正在加载组合资源 · {group.ReadyParts}/{group.TotalParts}";
        byte? state = WorldModelAssembly.SceneResource(owned.World);
        if (state is >= 9 and <= 13) return $"物体资源加载失败（{state}） · {owned.Path}";
        return owned.World switch
        {
            BGOObject model => model.IsModelReady ? "模型资源已就绪" : "正在加载模型资源",
            FurnitureObject furniture => furniture.IsReady() ? "家具组资源已就绪" : "正在加载家具组",
            _ => null
        };
    }
    public SceneObjectCreateResult Create(SceneObjectEntry entry, ActorBinding? caster = null, ActorBinding? target = null) =>
        CreateCore(entry, caster, target, prepareModelHidden: false);

    public SceneObjectCreateResult PreviewVfx(SceneObjectEntry entry, SceneObjectFrame frame, ActorBinding? caster = null, ActorBinding? target = null) =>
        CreateCore(entry, caster, target, prepareModelHidden: false, previewFrame: frame);

    SceneObjectCreateResult ISceneObjectDriver.CreateRoomDutyVfx(SceneObjectEntry entry) =>
        CreateCore(entry, null, null, prepareModelHidden: false, roomDutyVfx: true);

    internal SceneObjectCreateResult PrepareMapScenery(SceneObjectEntry entry) =>
        CreateCore(entry, null, null, prepareModelHidden: entry.Kind == SceneObjectKind.Model);

    internal bool IsMapModelReady(string id)
    {
        lock (gate)
            return objects.TryGetValue(id, out var owned) && owned.World is BGOObject { IsModelReady: true };
    }

    private SceneObjectCreateResult CreateCore(SceneObjectEntry entry, ActorBinding? caster, ActorBinding? target,
        bool prepareModelHidden, SceneObjectFrame? previewFrame = null, bool roomDutyVfx = false)
    {
        if (disposed) return SceneObjectCreateResult.Rejected;
        if (roomDutyVfx ? CanReadDetachedDutyScene?.Invoke() != true : !IsAvailable)
        {
            Status = "等待本地角色加载";
            return SceneObjectCreateResult.Waiting;
        }
        if (!Initialize(entry.IsVfx)) return SceneObjectCreateResult.Rejected;
        lock (gate)
        {
            if (objects.TryGetValue(entry.Id, out var current))
            {
                if (current.AssemblyError is { } assemblyError)
                {
                    Status = assemblyError;
                    return SceneObjectCreateResult.Rejected;
                }
                if (WorldModelAssembly.SceneResource(current.World) is >= 9 and <= 13)
                {
                    Status = PlacementStatus(current)!;
                    return SceneObjectCreateResult.Rejected;
                }
                if (previewFrame != null && current.Playback != null)
                {
                    current.PreviewWhilePaused = true;
                    current.LoggedPreviewStages ??= 0;
                    TryApply(entry.Id, previewFrame);
                    UpdateVfx(current);
                }
                return SceneObjectCreateResult.Started;
            }
        }
        if ((entry.Kind == SceneObjectKind.Furniture || entry.ModelParts?.Any(part => part.IsSharedGroup) == true) && !InitializeFurniture())
            return SceneObjectCreateResult.Rejected;
        if(!entry.IsLight&&entry.Kind!=SceneObjectKind.Prop&&(!ValidPath(entry.Path,entry.Kind)||!global::Brio.Resources.GameDataProvider.Instance.FileExists(entry.Path)))
        {Status="资源不存在或扩展名不匹配："+entry.Path;return SceneObjectCreateResult.Rejected;}
        if (entry.ModelParts is { } parts && parts.Any(part =>
            !SceneModelPart.Supports(part.Path) || !global::Brio.Resources.GameDataProvider.Instance.FileExists(part.Path)))
        {
            Status = "布局组合缺少模型资源 · " + entry.Path;
            return SceneObjectCreateResult.Rejected;
        }
        var frame=previewFrame ?? entry.Initial;var value=frame.Value;
        var transform=new Transform{Position=value.Position,Rotation=value.Rotation,Scale=value.Scale};
        var owned=new Owned{Id=entry.Id,Path=entry.Path,Last=frame.Clone(), Playback=entry.IsVfx ? new() : null,
            PreviewWhilePaused=previewFrame != null, RoomDutyVfx=roomDutyVfx, LoggedPreviewStages=previewFrame != null ? 0 : null};
        try
        {
            switch(entry.Kind)
            {
                case SceneObjectKind.Model:
                    if (entry.ModelParts is { Length: > 0 } models)
                    {
                        owned.World = new WorldModelAssembly(entry.Path, models, transform);
                        owned.AssemblyName = entry.Name;
                    }
                    else owned.World = new BGOObject(entry.Path, transform, prepareModelHidden);
                    break;
                case SceneObjectKind.StaticVfx:owned.World=new StaticVfxObject(entry.Path,vfx!,transform, managedPlayback: true);break;
                case SceneObjectKind.Prop:
                    var weapon=new WeaponCreateInfo();weapon.WeaponModelId.Id=entry.PropModel;weapon.WeaponModelId.Type=entry.PropType;weapon.WeaponModelId.Variant=entry.PropVariant;
                    owned.World=new BrioPropObject(weapon,transform);break;
                case SceneObjectKind.Furniture:owned.World=new FurnitureObject(entry.Path,sgl!,transform);break;
                case SceneObjectKind.PointLight:
                case SceneObjectKind.SpotLight:
                    owned.Light = new SceneLightInstance(entry.Kind);
                    if (owned.Light.Address == 0) { Status = "灯光入口未就绪。"; return SceneObjectCreateResult.Rejected; }
                    break;
                case SceneObjectKind.ActorVfx:
                    var source=caster==null?table.LocalPlayer:ActorResolver.Resolve(caster,table,null);
                    var dest=target==null?source:ActorResolver.Resolve(target,table,null);
                    if (source == null || dest == null || source.Address == 0 || dest.Address == 0)
                    {
                        Status = "等待角色 VFX 的施放者或目标绑定";
                        return SceneObjectCreateResult.Waiting;
                    }
                    if (caster is { LocalEntityGeneration: not 0 } &&
                            (source.Address != caster.NativeAddress || !ActorResolver.SameLifetime(caster, source)) ||
                        target is { LocalEntityGeneration: not 0 } &&
                            (dest.Address != target.NativeAddress || !ActorResolver.SameLifetime(target, dest)))
                    {
                        Status = "本地模拟单位的特效绑定已失效。";
                        return SceneObjectCreateResult.Rejected;
                    }
                    var sourceNative = (NativeGameObject*)source.Address;
                    var targetNative = (NativeGameObject*)dest.Address;
                    if (sourceNative->DrawObject == null || targetNative->DrawObject == null)
                    {
                        Status = "等待角色 VFX 的施放者和目标模型就绪";
                        return SceneObjectCreateResult.Waiting;
                    }
                    owned.Caster = source.Address;
                    owned.Target = dest.Address;
                    owned.Actor = (nint)vfx!.CreateActorVFX(entry.Path, sourceNative, targetNative);
                    if(owned.Actor!=0)vfx.AddHandledVFX(entry.Path);break;
            }
            if (owned.World is not WorldModelAssembly && owned.Address == 0)
            {
                Status = "原生创建拒绝 · " + entry.Path;
                owned.World?.Dispose();
                return entry.IsVfx ? SceneObjectCreateResult.Rejected : SceneObjectCreateResult.Waiting;
            }
            if (owned.World is not WorldModelAssembly && owned.Actor == 0) vfx!.ObserveSceneDestructor(owned.Address);
            lock (gate)
            {
                objects.Add(entry.Id, owned);
                removedEffects.Remove(entry.Id);
            }
            if (owned.Playback != null)
                UpdateVfx(owned);
            else if (!prepareModelHidden && !TryApply(entry.Id, frame))
            {
                Remove(entry.Id);
                Status = "原生参数应用失败 · " + entry.Path;
                return SceneObjectCreateResult.Rejected;
            }
            Status = PlacementStatus(owned) ?? (entry.IsVfx ? "已分配特效实例，等待原生播放" : "已生成：" + entry.Name);
            return SceneObjectCreateResult.Started;
        }
        catch (Exception ex)
        {
            if (Contains(entry.Id)) Remove(entry.Id);
            else ReleaseOwned(owned);
            Status = "生成失败：" + ex.Message;
            log.Warning(ex, "Brio world creation failed");
            return SceneObjectCreateResult.Rejected;
        }
    }

    private bool InitializeFurniture()
    {
        if (sgl != null) return true;
        if (sglFailed) return false;
        try
        {
            sgl = new SGLService(scanner);
            return true;
        }
        catch (Exception ex)
        {
            sglFailed = true;
            Status = "家具入口未就绪：" + ex.Message;
            log.Warning(ex, "Brio furniture initialization failed");
            return false;
        }
    }
    private static bool ValidPath(string path,SceneObjectKind kind)=>!string.IsNullOrWhiteSpace(path)&&path.IndexOf('\0')<0&&path.EndsWith(kind is SceneObjectKind.ActorVfx or SceneObjectKind.StaticVfx?".avfx":kind==SceneObjectKind.Furniture?".sgb":".mdl",StringComparison.OrdinalIgnoreCase);
    public bool TryApply(string id, SceneObjectFrame frame)
    {
        lock (gate)
        {
            if (!objects.TryGetValue(id, out var owned) || owned.AssemblyError != null ||
                owned.World is WorldModelAssembly { IsValid: false }) return false;
            var value = frame.Value;
            var last = owned.Last;
            if (owned.Light is { } light)
            {
                if (!owned.AppliedTransform || frame.Visible != last.Visible || value.Position != last.Value.Position ||
                    value.Rotation != last.Value.Rotation || value.Color != last.Value.Color ||
                    frame.LightRange != last.LightRange || frame.LightIntensity != last.LightIntensity || frame.LightAngle != last.LightAngle)
                {
                    if (!light.Apply(frame)) return false;
                    owned.AppliedTransform = true;
                }
                owned.Last = frame.Clone();
                return true;
            }
            VfxResourceInstance* resource = null;
            if (owned.World is { } world)
            {
                if (!owned.AppliedTransform || value.Position != last.Value.Position ||
                    value.Rotation != last.Value.Rotation || value.Scale != last.Value.Scale)
                    world.SetTransform(new() { Position = value.Position, Rotation = value.Rotation, Scale = value.Scale });
                if (world is StaticVfxObject effect && effect.VFX != null)
                {
                    resource = effect.VfxResource;
                    if (!owned.AppliedTransform || frame.Visible != last.Visible || value.Color != last.Value.Color)
                        effect.VFX->Color = StaticVfxObject.TintForVisibility(value.Color, frame.Visible);
                    if (resource != null && ((nint)resource != owned.Resource || frame.Intensity != last.Intensity))
                        effect.SetIntensity(frame.Intensity);
                }
                else if (!owned.AppliedTransform || frame.Visible != last.Visible)
                    world.IsVisible = frame.Visible;
            }
            if (owned.Actor != 0)
                resource = ((VfxData*)owned.Actor)->VfxResourceInstance;

            // The client pause routine can toggle a resource flag. A zero
            // speed override stays paused across repeated framework updates.
            float speed = paused && !owned.PreviewWhilePaused && !owned.RoomDutyVfx ? 0 : frame.Speed;
            if (resource != null && ((nint)resource != owned.Resource || speed != owned.AppliedSpeed))
            {
                vfx!.SetVFXSpeed(resource, speed);
                owned.AppliedSpeed = speed;
            }
            owned.Resource = (nint)resource;
            owned.AppliedTransform = true;
            if (!ReferenceEquals(last, frame)) owned.Last = frame.Clone();
            return true;
        }
    }
    public bool TryRead(string id, out SceneObjectFrame frame)
    {
        lock (gate)
        {
            if (!objects.TryGetValue(id, out var owned) || owned.AssemblyError != null ||
                owned.World is WorldModelAssembly { IsValid: false })
            {
                frame = new();
                return false;
            }
            frame = owned.Last.Clone();
            owned.Light?.Read(frame);
            if (owned.World is not WorldObject world) return true;

            var transform = world.GetTransform();
            var value = frame.Value;
            value.Position = transform.Position;
            value.Rotation = transform.Rotation;
            value.Scale = transform.Scale;
            frame.Visible = world.IsVisible;
            if (world is StaticVfxObject effect && effect.VFX != null)
            {
                var tint = (Vector4)effect.VFX->Color;
                frame.Visible = owned.Last.Visible;
                if (!frame.Visible) tint.W = owned.Last.Value.Color.W;
                value.Color = tint;
                if (effect.VfxResource != null)
                {
                    frame.Intensity = effect.Intensity;
                    if (!paused) frame.Speed = effect.Speed;
                }
            }
            frame.Value = value;
            return true;
        }
    }

    public IReadOnlyList<SceneObjectPart> GetParts(string id)
    {
        lock (gate)
            return objects.GetValueOrDefault(id)?.World switch
            {
                WorldModelAssembly assembly when assembly.IsValid => assembly.GetParts(),
                FurnitureObject furniture => furniture.GetModelParts(),
                _ => [],
            };
    }

    public IReadOnlyList<ScenePartPlacement> GetPartPlacements(string id, string? partId = null)
    {
        lock (gate)
            return objects.GetValueOrDefault(id)?.World switch
            {
                WorldModelAssembly assembly => assembly.GetPartPlacements(partId),
                FurnitureObject { IsVisible: true } furniture => furniture.GetPartPlacements(partId),
                _ => [],
            };
    }

    public void ApplyParts(string id, IReadOnlyDictionary<string, SceneObjectFrame> frames)
    {
        lock (gate)
        {
            if (!objects.TryGetValue(id, out var owned)) return;
            switch (owned.World)
            {
                case WorldModelAssembly assembly when assembly.IsValid:
                    assembly.ApplyParts(frames);
                    break;
                case FurnitureObject furniture:
                    if (EtheirysAssets.Group.Equals(owned.Path, StringComparison.OrdinalIgnoreCase))
                        owned.MaterialPartFrames = frames;
                    owned.PendingPartFrames = furniture.ApplyModelParts(frames) ? null : frames;
                    break;
            }
        }
    }
    private void Removed(nint address)
    {
        Owned? found;
        lock (gate)
        {
            if (ForgetAbandonedMaterialSwap(address)) return;
            foreach (var item in objects.Values)
            {
                if (item.World is WorldModelAssembly assembly && assembly.ForgetPart(address)) return;
                if (item.MaterialSwap?.World.Address != address) continue;
                ForgetWorld(item.MaterialSwap.World);
                item.MaterialSwap = null;
                item.MaterialPauseError = "亚伊太利斯待切换资源已由游戏释放。";
                return;
            }
            found = objects.Values.FirstOrDefault(item => item.Address == address);
            if (found == null) return;
            AbandonMaterialSwap(found);
            objects.Remove(found.Id);
            if (found.Playback is { } playback)
            {
                var last = found.NativeState ?? new SceneVfxNativeState(SceneVfxStage.Lost, address,
                    0, null, 0, 0, 0, null, null, found.Caster, found.Target, playback.StartRequests);
                var stage = playback.ObservedRunning ? SceneVfxStage.Ended : SceneVfxStage.Lost;
                removedEffects[found.Id] = last with { Stage = stage };
                ReportPreviewStage(found, removedEffects[found.Id]);
                log.Debug("AAA VFX {Id} {Path}: native removed instance {Address}, state {Stage}",
                    found.Id, found.Path, address, stage);
            }
        }
        Forget(found); // Original native destructor is about to run; never call it twice.
    }
    private void Forget(Owned owned)
    {
        owned.Light?.ForgetNative();
        ForgetWorld(owned.World);
        if(owned.Actor!=0){owned.Actor=0;vfx?.RemoveHandledVFX(owned.Path);}
    }

    private static void ForgetWorld(IWorldObject? world)
    {
        switch(world){case StaticVfxObject x:x.ForgetNative();break;case BGOObject x:x.ForgetNative();break;case BrioPropObject x:x.ForgetNative();break;case FurnitureObject x:x.ForgetNative();break;}
    }
    public void Remove(string id)
    {
        Owned? owned;
        lock (gate)
        {
            removedEffects.Remove(id);
            if (!objects.Remove(id, out owned)) return;
        }
        ReleaseOwned(owned);
    }

    private void ReleaseOwned(Owned owned)
    {
        ReleaseMaterialSwap(owned);
        owned.World?.Dispose();
        owned.Light?.Dispose();
        if (owned.Actor == 0) return;
        var pointer = (VfxData*)owned.Actor;
        owned.Actor = 0;
        try { vfx!.DestroyVFX(pointer); }
        finally { vfx!.RemoveHandledVFX(owned.Path); }
    }
    public void SetPaused(bool value)
    {
        paused = value;
        foreach (var owned in Snapshot())
        {
            owned.PreviewWhilePaused = false;
            TryApply(owned.Id, owned.Last);
        }
    }
    public bool IsPaused => paused;

    public bool CanRefreshStaticVfx(string id)
    {
        lock (gate)
            return !paused && objects.TryGetValue(id, out var owned) && owned.Last.Visible && owned.Last.Value.Color.W > 0f &&
                owned.Last.Speed > 0f && owned.Playback is { ObservedRunning: true } &&
                owned.World is StaticVfxObject { NeedsRefresh: true };
    }

    public SceneVfxNativeState? ReadVfxState(string id)
    {
        lock (gate)
        {
            if (objects.TryGetValue(id, out var owned)) return owned.NativeState;
            return removedEffects.TryGetValue(id, out var state) ? state : null;
        }
    }

    public bool CanLoopEndedVfx(string id) => ReadVfxState(id)?.Stage == SceneVfxStage.Ended;

    public void ForgetVfxState(string id)
    {
        lock (gate) removedEffects.Remove(id);
    }

    private void UpdateVfx(Owned owned)
    {
        lock (gate)
        {
            if (objects.GetValueOrDefault(owned.Id) != owned || owned.Playback is not { } playback) return;
            var effect = owned.World as StaticVfxObject;
            bool visible = owned.Last.Visible && (effect == null || owned.Last.Value.Color.W > 0f);
            bool playbackPaused = (paused && !owned.PreviewWhilePaused && !owned.RoomDutyVfx) || owned.Last.Speed == 0;
            bool advancing = !playbackPaused && visible;
            var resource = Resource(owned, effect);
            bool running = playback.StartRequests > 0 && Active(effect, resource);
            bool ready = LoadState(resource) == 7;
            // A new ready job can reset playback speed without replacing its resource instance.
            if (ready && owned.NativeState is { LoadState: not 7 } && resource != null &&
                resource->Speed != (playbackPaused ? 0f : owned.Last.Speed))
                owned.AppliedSpeed = float.NaN;
            if (playback.RequestStart(effect != null, running, ready, advancing))
            {
                effect!.Resume();
                if (objects.GetValueOrDefault(owned.Id) != owned) return;
                // Commit the scene transform after starting, as VFXEditor does.
                // A native start can also initialise render and resource parameters.
                owned.AppliedTransform = false;
                owned.Resource = 0;
            }
            if (!TryApply(owned.Id, owned.Last) || objects.GetValueOrDefault(owned.Id) != owned) return;
            resource = Resource(owned, effect);
            byte? load = LoadState(resource);
            running = (effect == null || playback.StartRequests > 0 && (load == 7 || resource != null && resource->JobHandle != 0)) &&
                Active(effect, resource);
            var stage = playback.Observe(running, load == 7, visible, playbackPaused, Environment.TickCount64);
            var sample = new SceneVfxNativeState(stage, owned.Address, (nint)resource, load,
                resource == null ? 0 : resource->ActiveFlag, resource == null ? 0 : resource->JobHandle,
                resource == null ? 0 : resource->Speed, effect?.VFX == null ? null : ((VFXObject*)effect.VFX)->Alpha,
                effect?.VFX == null ? null : effect.VFX->SomeFlags, owned.Caster, owned.Target, playback.StartRequests);
            if (owned.NativeState?.Stage != stage)
                log.Debug("AAA VFX {Id} {Path} transitioned {Stage}; native={Object} resource={Resource}, load={Load}, flags={Flags}, job={Job}, alpha={Alpha}, speed={Speed}, caster={Caster}, target={Target}, starts={Starts}",
                    owned.Id, owned.Path, stage, sample.ObjectAddress, sample.ResourceAddress, sample.LoadState,
                    sample.ResourceFlags, sample.Job, sample.Alpha, sample.Speed, sample.Caster, sample.Target, sample.StartRequests);
            ReportPreviewStage(owned, sample);
            owned.NativeState = sample;
        }
    }

    private void ReportPreviewStage(Owned owned, SceneVfxNativeState sample)
    {
        int bit = 1 << (int)sample.Stage;
        if (owned.LoggedPreviewStages is not { } stages || (stages & bit) != 0) return;
        owned.LoggedPreviewStages = stages | bit;
        log.Information("AAA VFX preview {Kind} {Path} at {Position}: id={Id}, instance={Native}, directorPaused={Paused}, stage={Stage}, resourceLoad={Load}, speed={Speed}, staticStarts={Starts}, job={Job}, caster={Caster}, target={Target}",
            owned.Actor != 0 ? SceneObjectKind.ActorVfx : SceneObjectKind.StaticVfx, owned.Path, owned.Last.Value.Position,
            owned.Id, sample.ObjectAddress, paused, sample.Stage, sample.LoadState, sample.Speed, sample.StartRequests,
            sample.Job, sample.Caster, sample.Target);
    }

    private bool Active(StaticVfxObject? effect, VfxResourceInstance* resource) =>
        effect != null ? effect.IsActive() : vfx!.IsActiveResource(resource);

    private static VfxResourceInstance* Resource(Owned owned, StaticVfxObject? effect) =>
        effect != null ? effect.VfxResource : owned.Actor == 0 ? null : ((VfxData*)owned.Actor)->VfxResourceInstance;

    private static byte? LoadState(VfxResourceInstance* resource)
    {
        if (resource == null || resource->VfxResourceHandle == null) return null;
        var apricot = resource->VfxResourceHandle->ApricotResourceHandle;
        return apricot == null ? null : apricot->LoadState;
    }

    private Owned[] Snapshot(){lock(gate)return objects.Values.ToArray();}

    internal IReadOnlySet<nint> ReadOwnedSceneGroups()
    {
        lock (gate)
            return objects.Values.Where(value => value.World is FurnitureObject)
                .Select(value => value.Address).ToHashSet();
    }

    internal IReadOnlySet<nint> ReadOwnedStaticVfxGraphics()
    {
        lock (gate)
            return objects.Values.Where(item => item.World is StaticVfxObject && item.Address != 0)
                .Select(item => item.Address).ToHashSet();
    }
    public void Update()
    {
        if(disposed)return;
        ReleaseAbandonedMaterialSwaps();
        if(table.LocalPlayer==null){Clear();return;}
        int remainingParts = AssemblyPartsPerUpdate;
        long remainingTicks = AssemblyCreationTicks;
        foreach(var owned in Snapshot())
        {
            if (owned.World is WorldModelAssembly assembly)
            {
                UpdateAssembly(owned, assembly, ref remainingParts, ref remainingTicks);
                continue;
            }
            if (owned.World is FurnitureObject furniture) furniture.PrepareSceneProp();
            if (owned.World is BGOObject model) model.FinishPendingPlacement();
            if (owned.MaterialSwap != null) UpdateMaterialSwap(owned);
            if (owned.PendingPartFrames is { } frames && owned.World is FurnitureObject pending && pending.IsReady())
                ApplyParts(owned.Id, frames);
            if (owned.Playback != null) UpdateVfx(owned);
        }
    }

    private void UpdateAssembly(Owned owned, WorldModelAssembly assembly, ref int remainingParts, ref long remainingTicks)
    {
        if (!assembly.IsValid)
        {
            if (assembly.IsComplete) Remove(owned.Id);
            else RejectAssembly(owned, assembly, "生成期间原生部件已被释放。");
            return;
        }
        if (assembly.IsComplete)
        {
            assembly.Update();
            if (assembly.FailedResource is { } failed) RejectAssembly(owned, assembly, "资源加载失败 · " + failed);
            return;
        }
        if (remainingParts <= 0 || remainingTicks <= 0) return;

        try
        {
            lock (gate)
            {
                if (objects.GetValueOrDefault(owned.Id) != owned) return;
                assembly.CreateBatch(ref remainingParts, ref remainingTicks, CreateAssemblyPart, vfx!.ObserveSceneDestructor);
            }
            if (!assembly.IsValid)
            {
                RejectAssembly(owned, assembly, "生成期间原生部件已被释放。");
                return;
            }
            Status = PlacementStatus(owned)!;
        }
        catch (Exception ex)
        {
            RejectAssembly(owned, assembly, ex.Message);
            log.Warning(ex, "Brio model assembly creation failed");
        }
    }

    private WorldObject CreateAssemblyPart(SceneModelPart part, Transform transform) =>
        part.IsSharedGroup ? new FurnitureObject(part.Path, sgl!, transform, part.InitialDoorState)
            : new BGOObject(part.Path, transform, prepareHidden: true);

    private void RejectAssembly(Owned owned, WorldModelAssembly assembly, string reason)
    {
        lock (gate)
        {
            if (objects.GetValueOrDefault(owned.Id) != owned) return;
            // The rejected handle prevents timeline recovery from repeatedly allocating a failed group.
            // Removing the scene object, disabling it, or clearing the scene drops the handle.
            Status = owned.AssemblyError = $"组合生成失败 · {owned.AssemblyName} · {reason}";
            owned.World = null;
        }
        assembly.Dispose();
    }

    public void Clear()
    {
        foreach (var owned in Snapshot()) Remove(owned.Id);
        lock (gate) removedEffects.Clear();
        ReleaseAbandonedMaterialSwaps();
    }
    public void Dispose(){if(disposed)return;Clear();disposed=true;etheirysPause?.Dispose();if(vfx!=null){vfx.NativeRemoved-=Removed;vfx.Dispose();}}
}
