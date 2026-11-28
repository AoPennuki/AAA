using Brio.Core;
using Brio.Game.Core;
using Brio.Game.VFX.Intertop;
using Brio.Resources;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using System;
using System.Numerics;

namespace Brio.Game.WorldObjects.Objects;

public unsafe class StaticVfxObject : WorldObject
{
    // VFXEditor 1.9.4.6 StaticVfx uses this scene object pool for standalone effects.
    // Copyright 2021 Michael Kaminsky. See LICENSES/VFXEditor-MIT.txt.
    private const string StaticVfxPool = "Client.System.Scheduler.Instance.VfxObject";
    private readonly VFXService _vFXService;
    private readonly bool managedPlayback;

    public VfxObject* VFX;
    public DateTime Expires;

    public bool IsLooping = false;
    public bool WantsReload = false;
    public bool ShouldResume = true;
    public bool ShouldStartWithoutSpeed = false;

    public bool Moved = false;

    public bool NeedsRefresh => IsValid && DateTime.UtcNow >= Expires;
    public int VfxRefreshIntervalSeconds { get; set; } = 15;

    public override WorldObjectType ObjectType => WorldObjectType.StaticVfx;
    public override string FriendlyName { get; protected set; } = "VFX";

    public override string FriendlyPath
    {
        get
        {
            if(string.IsNullOrEmpty(field))
            {
                var info = GameDataProvider.Instance.PathDatabase.GetPathDataByPath(Path);
                if(info != null)
                    FriendlyName = info.Name;
                return field = System.IO.Path.GetFileNameWithoutExtension(Path);
            }
            else
                return field;
        }
        set;
    }

    public override nint Address => (nint)VFX;

    public VfxResourceInstance* VfxResource => VFX == null ? null : (VfxResourceInstance*)VFX->VfxResourceInstance;

    public Vector3 Intensity => IsValid && VfxResource != null ? VfxResource->Intensity : Vector3.Zero;
    public float Speed => IsValid && VfxResource != null ? VfxResource->Speed : 0f;

    public override bool IsVisible
    {
        get => IsValid && ((VFXObject*)VFX)->Alpha > 0f;
        set
        {
            if(IsValid)
                ((VFXObject*)VFX)->Alpha = value ? 1f : 0f;
        }
    }

    public StaticVfxObject(string path, VFXService vFXService, Transform transform, bool managedPlayback = false)
    {
        this.managedPlayback = managedPlayback;
        ShouldResume = !managedPlayback;
        Path = path;
        _vFXService = vFXService;

        Transform = transform;
        OriginalTransform = Transform;

        Create();
    }

    private void Create()
    {
        _vFXService.AddHandledVFX(Path);
        VFX = VfxObject.Create(Path, managedPlayback ? StaticVfxPool : string.Empty);
        if(!IsValid) { _vFXService.RemoveHandledVFX(Path); return; }

        if (!managedPlayback) VFX->SomeFlags &= 0xF7;
        if (ShouldResume) VFX->Update(0f);

        SetTransform(Transform);

        if(IsValid)
        {
            if (ShouldResume) Resume();
            else ScheduleRefresh();

            IsVisible = true;
        }
    }

    public override void Recreate(string path)
    {
        Destroy();
        Path = path;
        PathMeta = null;
        FriendlyPath = string.Empty;
        VFX = null;
        Create();
    }

    public void Reload()
    {
        Destroy(); Create(); IsDirty = false;
    }

    public void CheckRefresh()
    {
        if(!NeedsRefresh || !IsLooping)
            return;

        if(IsValid)
            Destroy();

        Reload();
    }


    public void Resume()
    {
        if(!IsValid) return;

        _vFXService.PlayStaticVFX(VFX);
        ScheduleRefresh();
    }

    private void ScheduleRefresh() =>
        Expires = DateTime.UtcNow + TimeSpan.FromSeconds(VfxRefreshIntervalSeconds);

    internal static Vector4 TintForVisibility(Vector4 tint, bool visible) =>
        visible ? tint : new Vector4(tint.X, tint.Y, tint.Z, 0f);

    public void Pause()
    {
        if(!IsValid) return;

        _vFXService.PauseVFX(VfxResource);
    }

    public bool IsActive()
    {
        if(!IsValid) return false;

        return _vFXService.IsActiveStatic(VFX);
    }

    public void SetSpeed(float speed)
    {
        if(!IsValid) return;

        _vFXService.SetVFXSpeed(VfxResource, speed);
    }

    public void SetIntensity(Vector3 intensity)
    {
        if(!IsValid || VfxResource == null) return;

        VfxResource->Intensity = intensity;

        VFX->NotifyTransformChanged();
        VFX->UpdateCulling();
    }

    public override Transform GetTransform()
    {
        if(!IsValid) return Transform.Identity;
        return new Transform { Position = VFX->Position, Rotation = VFX->Rotation, Scale = VFX->Scale };
    }
    public override void SetTransform(Transform transform)
    {
        Transform = transform;

        if(!IsValid) return;
        VFX->Position = transform.Position;
        VFX->Rotation = transform.Rotation;
        VFX->Scale = transform.Scale;

        if (managedPlayback)
            VFX->UpdateTransforms(true);
        else
        {
            VFX->NotifyTransformChanged();
            VFX->UpdateCulling();
        }

        if(ShouldResume)
            Resume();

        Moved = true;
    }

    public override void Destroy()
    {
        if(VFX == null) return;
        var owned = VFX; VFX = null;
        owned->CleanupRender(); owned->Dtor(1);
        _vFXService.RemoveHandledVFX(Path);
    }

    public void ForgetNative() { if(VFX == null) return; VFX = null; _vFXService.RemoveHandledVFX(Path); }

    public override void Dispose()
    {
        if(IsValid)
            Destroy();

        VFX = null;

        GC.SuppressFinalize(this);
    }
}
