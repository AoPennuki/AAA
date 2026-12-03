using Brio.Core;
using Brio.Resources;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using System;

using BrioBgObjectEx = Brio.Game.WorldObjects.Interop.BgObjectEx;

namespace Brio.Game.WorldObjects.Objects;

// this name makes me giggle
public unsafe class BGOObject : WorldObject
{
    public BrioBgObjectEx* BgObject;
    private bool placementPending;
    private bool requestedVisibility = true;

    public override WorldObjectType ObjectType => WorldObjectType.BgObject;
    public override string FriendlyName { get; protected set; } = "World Object";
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

    public override nint Address => (nint)BgObject;

    public override bool IsVisible
    {
        get => IsValid && requestedVisibility;
        set
        {
            requestedVisibility = value;
            if (!IsValid) return;
            BgObject->Transparency = value ? (byte)0 : (byte)255;
            if (IsModelReady) BgObject->BaseObject.IsVisible = value;
        }
    }

    public BGOObject(string path, Transform transform) : this(path, transform, prepareHidden: false) { }

    internal BGOObject(string path, Transform transform, bool prepareHidden)
    {
        Path = path;
        Transform = transform;
        OriginalTransform = Transform;
        Create(path, prepareHidden);
    }

    internal byte? ResourceLoadState => IsValid && BgObject->BaseObject.ModelResourceHandle != null
        ? BgObject->BaseObject.ModelResourceHandle->LoadState : null;
    internal bool IsModelReady => ResourceLoadState == 7;

    internal void FinishPendingPlacement()
    {
        if (placementPending && IsModelReady) SetTransform(Transform);
    }

    private void Create(string path, bool prepareHidden = false)
    {
        BgObject = BrioBgObjectEx.Create(path);
        if (!IsValid) return;
        IsVisible = !prepareHidden;
        SetTransform(Transform);
    }

    public override void Recreate(string path)
    {
        Destroy();
        Path = path;
        PathMeta = null;
        FriendlyPath = string.Empty;
        BgObject = null;
        Create(path);
    }

    public override Transform GetTransform()
    {
        if(!IsValid) return Transform.Identity;
        var bg = (BgObject*)BgObject;
        return new Transform { Position = bg->Position, Rotation = bg->Rotation, Scale = bg->Scale };
    }
    public override void SetTransform(Transform transform)
    {
        Transform = transform;

        if(!IsValid) return;
        var bg = (BgObject*)BgObject;
        bg->Position = transform.Position;
        bg->Rotation = transform.Rotation;
        bg->Scale = transform.Scale;

        bg->IsTransformChanged = true;
        placementPending = !IsModelReady;
        if (placementPending) return;
        // Async model setup may replace the original bounds, flags and cached matrices.
        // Commit the latest placement once the resource the draw object uses is ready.
        bg->IsVisible = requestedVisibility;
        BgObject->Transparency = requestedVisibility ? (byte)0 : (byte)255;
        bg->UpdateTransforms(false);
        bg->UpdateCulling();
    }

    public override void Destroy()
    {
        if(!IsValid) return;

        // This is done this way because, well I am not sure. My head hurts,
        // has to be done this way or boom, dont know what I did wrong
        var owned=(BgObject*)Address; BgObject=null;
        owned->CleanupRender();
        owned->Dtor(1);
    }

    public void ForgetNative() => BgObject = null;

    public override void Dispose()
    {
        if(IsValid)
            Destroy();

        BgObject = null;

        GC.SuppressFinalize(this);
    }

}
