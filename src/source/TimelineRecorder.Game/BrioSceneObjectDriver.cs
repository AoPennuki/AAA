// Owns original Brio world objects and VFXEditor-observed native VFX instances.
#nullable enable
using System;
using System.Linq;
using System.Collections.Generic;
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
public unsafe sealed class BrioSceneObjectDriver:ISceneObjectDriver
{
    private sealed class Owned
    {public string Id="";public IWorldObject? World;public SceneLightInstance? Light;public nint Actor;public string Path="";public SceneObjectFrame Last=new();public bool AppliedTransform;
        public nint Resource;public float AppliedSpeed=float.NaN;
        public SceneVfxPlaybackState? Playback;
        public SceneVfxNativeState? NativeState;
        public bool PreviewWhilePaused;
        public int? LoggedPreviewStages;
        public nint Caster, Target;
        public nint Address=>World?.Address??Light?.Address??Actor;}
    private readonly Dictionary<string,Owned> objects=new(StringComparer.Ordinal);
    private readonly Dictionary<string, SceneVfxNativeState> removedEffects = new(StringComparer.Ordinal);
    private readonly object gate=new();
    private readonly IClientState client;private readonly IObjectTable table;private readonly ISigScanner scanner;private readonly IGameInteropProvider interop;private readonly IPluginLog log;
    private VFXService? vfx;private SGLService? sgl;private bool failed,sglFailed,disposed,paused;
    public string Status {get;private set;}="";
    public bool IsAvailable=>!disposed&&!failed&&(client.IsLoggedIn||client.IsGPosing)&&table.LocalPlayer!=null;
    public Vector3? Anchor=>table.LocalPlayer?.Position;
    public BrioSceneObjectDriver(IClientState client,IObjectTable table,ISigScanner scanner,IGameInteropProvider interop,IPluginLog log)
    {this.client=client;this.table=table;this.scanner=scanner;this.interop=interop;this.log=log;SceneObjectLog.Log=log;}
    private bool Initialize()
    {
        if(vfx!=null)return true;if(failed||disposed)return false;
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Environment.ProcessPath);
            if (directory == null || System.IO.File.ReadAllText(System.IO.Path.Combine(directory, "ffxivgame.ver")).Trim() != "2026.11.03.0000.0000")
                throw new InvalidOperationException("世界物体与 VFX 使用 CN 7.58 客户端入口。");
            vfx = new(scanner, interop);
            vfx.NativeRemoved += Removed;
            return true;
        }
        catch(Exception ex){failed=true;Status="世界物体入口未就绪："+ex.Message;log.Warning(ex,"World native initialization failed");return false;}
    }
    public bool Contains(string id){lock(gate)return objects.ContainsKey(id);}
    public SceneObjectCreateResult Create(SceneObjectEntry entry, ActorBinding? caster = null, ActorBinding? target = null) =>
        CreateCore(entry, caster, target, prepareModelHidden: false);

    public SceneObjectCreateResult PreviewVfx(SceneObjectEntry entry, SceneObjectFrame frame, ActorBinding? caster = null, ActorBinding? target = null) =>
        CreateCore(entry, caster, target, prepareModelHidden: false, previewFrame: frame);

    internal SceneObjectCreateResult PrepareMapScenery(SceneObjectEntry entry) =>
        CreateCore(entry, null, null, prepareModelHidden: entry.Kind == SceneObjectKind.Model);

    internal bool IsMapModelReady(string id)
    {
        lock (gate)
            return objects.TryGetValue(id, out var owned) && owned.World is BGOObject { IsModelReady: true };
    }

    private SceneObjectCreateResult CreateCore(SceneObjectEntry entry, ActorBinding? caster, ActorBinding? target,
        bool prepareModelHidden, SceneObjectFrame? previewFrame = null)
    {
        if (disposed || failed) return SceneObjectCreateResult.Rejected;
        if (!IsAvailable)
        {
            Status = "等待本地角色加载";
            return SceneObjectCreateResult.Waiting;
        }
        if (!Initialize()) return SceneObjectCreateResult.Rejected;
        lock (gate)
        {
            if (objects.TryGetValue(entry.Id, out var current))
            {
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
        if (entry.Kind == SceneObjectKind.Furniture && !InitializeFurniture())
            return SceneObjectCreateResult.Rejected;
        if(!entry.IsLight&&entry.Kind!=SceneObjectKind.Prop&&(!ValidPath(entry.Path,entry.Kind)||!global::Brio.Resources.GameDataProvider.Instance.FileExists(entry.Path)))
        {Status="资源不存在或扩展名不匹配："+entry.Path;return SceneObjectCreateResult.Rejected;}
        var frame=previewFrame ?? entry.Initial;var value=frame.Value;
        var transform=new Transform{Position=value.Position,Rotation=value.Rotation,Scale=value.Scale};
        var owned=new Owned{Id=entry.Id,Path=entry.Path,Last=frame.Clone(), Playback=entry.IsVfx ? new() : null,
            PreviewWhilePaused=previewFrame != null, LoggedPreviewStages=previewFrame != null ? 0 : null};
        try
        {
            switch(entry.Kind)
            {
                case SceneObjectKind.Model:owned.World=new BGOObject(entry.Path, transform, prepareModelHidden);break;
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
            if (owned.Address == 0)
            {
                Status = "原生创建拒绝 · " + entry.Path;
                owned.World?.Dispose();
                return entry.IsVfx ? SceneObjectCreateResult.Rejected : SceneObjectCreateResult.Waiting;
            }
            if(owned.Actor==0)vfx!.ObserveSceneDestructor(owned.Address);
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
            Status = entry.IsVfx ? "已分配特效实例，等待原生播放" : "已生成：" + entry.Name;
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
            if (!objects.TryGetValue(id, out var owned)) return false;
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
            float speed = paused && !owned.PreviewWhilePaused ? 0 : frame.Speed;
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
            if (!objects.TryGetValue(id, out var owned))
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
    private void Removed(nint address)
    {
        Owned? found;
        lock (gate)
        {
            found = objects.Values.FirstOrDefault(item => item.Address == address);
            if (found == null) return;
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
        switch(owned.World){case StaticVfxObject x:x.ForgetNative();break;case BGOObject x:x.ForgetNative();break;case BrioPropObject x:x.ForgetNative();break;case FurnitureObject x:x.ForgetNative();break;}
        if(owned.Actor!=0){owned.Actor=0;vfx?.RemoveHandledVFX(owned.Path);}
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
            bool playbackPaused = (paused && !owned.PreviewWhilePaused) || owned.Last.Speed == 0;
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
    public void Update()
    {
        if(disposed)return;
        if(table.LocalPlayer==null){Clear();return;}
        foreach(var owned in Snapshot())
        {
            if(owned.World is FurnitureObject furniture&&furniture.IsDirty&&furniture.IsReady())
            {furniture.SGL->Instances.SetCollidersActive(false);furniture.UpdateVisualState();furniture.IsDirty=false;}
            if (owned.Playback != null) UpdateVfx(owned);
        }
    }
    public void Clear()
    {
        foreach (var owned in Snapshot()) Remove(owned.Id);
        lock (gate) removedEffects.Clear();
    }
    public void Dispose(){if(disposed)return;Clear();disposed=true;if(vfx!=null){vfx.NativeRemoved-=Removed;vfx.Dispose();}}
}
