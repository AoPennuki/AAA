using Brio.Core;
using Brio.Game.Core;
using Brio.Resources;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Node;
using System;
using System.Collections.Generic;
using System.Numerics;
using TimelineRecorder.Timeline;
using TimelineRecorder.Game;
using BrioTransform = Brio.Core.Transform;
using CSLayoutTransform = FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform;
using CSSceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace Brio.Game.WorldObjects.Objects;

public unsafe class FurnitureObject : WorldObject
{
    private const int ApplyLayoutActionVTable = 10;
    private const byte DefaultStainID = 0;

    private readonly SGLService _sGLService;
    private readonly SceneModelDoorState initialDoorState;
    private nint appliedDoorController;

    private bool placementPending;
    private readonly Dictionary<string, (nint Node, CSLayoutTransform Transform)> modelPartBases = new(StringComparer.Ordinal);
    public SharedGroupLayoutInstance* SGL;

    public bool VsualStateDirty = true;

    public float Transparency { get; private set; }
    public byte StainID { get; private set; } = DefaultStainID;

    public bool IsCustomColor { get; private set; } = false;
    public Vector4 CustomColor { get; private set; } = Vector4.One;

    public override WorldObjectType ObjectType => WorldObjectType.Furniture;
    public override string FriendlyName { get; protected set; } = string.Empty;
    public override string FriendlyPath
    {
        get
        {
            if(string.IsNullOrEmpty(field))
            {
                return field = System.IO.Path.GetFileNameWithoutExtension(Path);
            }
            else
                return field;
        }
        set;
    }

    public override nint Address => (nint)SGL;

    public override bool IsVisible
    {
        get => IsValid && field;
        set
        {
            if(IsValid)
                SGL->SetActive(field = value);

            IsDirty = true;
        }
    } = true;

    public FurnitureObject(string path, SGLService sGLService, BrioTransform transform)
        : this(path, sGLService, transform, SceneModelDoorState.Automatic) { }

    internal FurnitureObject(string path, SGLService sGLService, BrioTransform transform, SceneModelDoorState initialDoorState)
    {
        Path = path;
        _sGLService = sGLService;
        this.initialDoorState = initialDoorState;

        Transform = transform;
        OriginalTransform = Transform;

        Create();
    }

    private void Create()
    {
        appliedDoorController = 0;
        var sglTransform = ToLayoutTransform(Transform);

        SGL = _sGLService.CreateSGL(Path, sglTransform);
        if(!IsValid)
            return;

        IsDirty = true;

        TimelineRecorder.Game.SceneObjectLog.Debug("Created SGL at address: " + ((nint)SGL).ToString("X"));

        _sGLService.SetupStains(SGL);

        SGL->SetTransformImpl(&sglTransform);
        placementPending = true;

        VsualStateDirty = true;

        ClearColor();
    }

    public override void Recreate(string path)
    {
        Destroy();
        Path = path;
        FriendlyPath = string.Empty;
        PathMeta = null;
        SGL = null;
        Create();
    }

    public bool IsReady()
    {
        return SGL != null && SGL->VirtualTable != null && SGL->IsPrimaryLoaded();
    }

    internal byte? ResourceLoadState => SGL != null && SGL->ResourceHandle != null ? SGL->ResourceHandle->LoadState : null;

    internal void PrepareSceneProp()
    {
        if ((!IsDirty && !placementPending && initialDoorState == SceneModelDoorState.Automatic) || !IsReady()) return;
        if (placementPending)
        {
            SetTransform(Transform);
            SGL->SetActive(IsVisible);
        }
        ApplyInitialDoorState();
        if (!IsDirty) return;
        SGL->Instances.SetCollidersActive(false);
        UpdateVisualState();
        IsDirty = false;
    }

    internal IReadOnlyList<SceneObjectPart> GetModelParts()
    {
        if (!IsReady() || (initialDoorState != SceneModelDoorState.Automatic && appliedDoorController == 0)) return [];
        var parts = new List<SceneObjectPart>();
        WalkModelParts((part, address, _) =>
        {
            var position = modelPartBases.TryGetValue(part.Id, out var basis) && basis.Node == address
                ? basis.Transform.Translation : ((ChildNodeInstance*)address)->Transform.Translation;
            parts.Add(part with { LocalPosition = position });
        });
        return parts;
    }

    internal IReadOnlyList<ScenePartPlacement> GetPartPlacements(string partId)
    {
        if (!IsReady() || (initialDoorState != SceneModelDoorState.Automatic && appliedDoorController == 0)) return [];
        var placements = new List<ScenePartPlacement>();
        nint lastParent = 0;
        BrioTransform parent = default;
        WalkModelParts((part, address, owner) =>
        {
            if (lastParent != owner)
            {
                var transform = ((SharedGroupLayoutInstance*)owner)->GetTransformImpl();
                if (transform == null) return;
                parent = ToBrioTransform(*transform);
                lastParent = owner;
            }
            var current = ToBrioTransform(((ChildNodeInstance*)address)->Transform);
            var authored = modelPartBases.TryGetValue(part.Id, out var basis) && basis.Node == address
                ? ToBrioTransform(basis.Transform) : current;
            placements.Add(new(part, parent, authored, ScenePartPlacement.Compose(parent, current)));
        }, partId);
        return placements;
    }

    internal bool ApplyModelParts(IReadOnlyDictionary<string, SceneObjectFrame> frames)
    {
        if (frames.Count == 0 && modelPartBases.Count == 0) return true;
        if (!IsReady() || !ApplyInitialDoorState()) return false;
        bool changed = false;
        WalkModelParts((part, address, _) =>
        {
            var node = (ChildNodeInstance*)address;
            if (!frames.TryGetValue(part.Id, out var frame))
            {
                if (modelPartBases.Remove(part.Id, out var old) && old.Node == address)
                {
                    node->Transform = old.Transform;
                    changed = true;
                }
                return;
            }
            if (!modelPartBases.TryGetValue(part.Id, out var basis) || basis.Node != address)
                modelPartBases[part.Id] = basis = (address, node->Transform);

            var authored = basis.Transform;
            var value = frame.Value;
            var translation = authored.Translation + value.Position;
            var rotation = Quaternion.Normalize(authored.Rotation * value.Rotation);
            var scale = authored.Scale * value.Scale;
            if (node->Transform.Translation == translation && node->Transform.Rotation == rotation && node->Transform.Scale == scale)
                return;
            node->Transform.Translation = translation;
            node->Transform.Rotation = rotation;
            node->Transform.Scale = scale;
            changed = true;
        });
        if (frames.Count == 0) modelPartBases.Clear();
        if (changed) SGL->Instances.ApplyTransforms();
        return true;
    }

    private bool ApplyInitialDoorState()
    {
        if (initialDoorState == SceneModelDoorState.Automatic) return true;
        var controller = SGL->ActionController1;
        if (controller == null || controller->Owner != SGL || controller->AnimationType is < 1 or > 3) return false;
        if (appliedDoorController == (nint)controller && controller->AnimationType == (uint)initialDoorState) return true;

        // The CN 7.58 SharedGroup SetProperties path sends the LGB state to this door action slot.
        // Its final argument is zero when selecting the initial pose without a transition.
        var vtable = *(nint**)controller;
        if (vtable == null || vtable[ApplyLayoutActionVTable] == 0) return false;
        var apply = (delegate* unmanaged<SGActionController*, int, byte, byte>)vtable[ApplyLayoutActionVTable];
        if (apply(controller, (int)initialDoorState, 0) == 0) return false;
        appliedDoorController = (nint)controller;
        IsDirty = true;
        return true;
    }

    private void WalkModelParts(Action<SceneObjectPart, nint, nint> visit, string requested = null) =>
        Walk(SGL, "sgb", 0, visit, requested);

    private static void Walk(SharedGroupLayoutInstance* group, string parent, int depth,
        Action<SceneObjectPart, nint, nint> visit, string requested)
    {
        if (depth > 4) return;
        foreach (var child in group->Instances.Instances)
        {
            var node = child.Value;
            if (node == null || node->Instance == null) continue;
            var instance = node->Instance;
            string route = $"{parent}/{instance->IndexInPrefab}";
            if (requested != null && !requested.StartsWith(route + "/", StringComparison.Ordinal)) continue;
            if (instance->Id.Type == InstanceType.SharedGroup)
            {
                Walk((SharedGroupLayoutInstance*)instance, route, depth + 1, visit, requested);
                continue;
            }
            if (instance->Id.Type is not (InstanceType.BgPart or InstanceType.Vfx)) continue;
            var path = instance->GetPrimaryPath().ToString();
            if (string.IsNullOrWhiteSpace(path) ||
                !(path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)))
                continue;
            path = global::Brio.Resources.Extra.PathData.Normalize(path);
            path = TimelineRecorder.Game.EtheirysAssets.SourceModelPath(path);
            var id = $"{route}/{path}";
            if (requested == null || requested == id) visit(new(id, path), (nint)node, (nint)group);
        }
    }

    public void SetTransparency(float transparency)
    {
        Transparency = Math.Clamp(transparency, 0f, 1f);
        UpdateVisualState();
    }

    public void SetStain(byte stainId)
    {
        StainID = stainId;
        IsCustomColor = false;

        UpdateVisualState();
    }

    public void SetCustomColor(Vector4 color)
    {
        CustomColor = color.ToOpaqueNormalizedColor();
        IsCustomColor = true;

        UpdateVisualState();
    }

    public void ClearColor()
    {
        StainID = DefaultStainID;
        IsCustomColor = false;
        CustomColor = Vector4.One;

        UpdateVisualState();
    }

    public bool UpdateVisualState()
    {
        VsualStateDirty = true;

        if(SGL == null || !IsReady())
            return false;

        if(!TryApplyTransparency())
            return false;

        if(!TryApplyColor())
            return false;

        VsualStateDirty = false;
        return true;

        bool TryApplyTransparency()
        {
            if(!HasChildInstances(SGL))
                return false;

            ApplyToChildInstances(&SGL->Instances, Transparency, null, applyTransparency: true);
            return true;
        }

        bool TryApplyColor()
        {
            if(IsCustomColor)
            {
                if(!HasChildInstances(SGL))
                    return false;

                var color = CustomColor.ToByteColor();
                ApplyToChildInstances(&SGL->Instances, 0f, &color, applyStain: true);
                return true;
            }

            if(SGL->StainInfo != null && SGL->TryApplyStain(StainID))
                return true;

            if(!GetNativeStainColor(StainID, out var sColor))
                return false;

            ApplyToChildInstances(&SGL->Instances, 0f, &sColor, applyStain: true);
            return true;
        }

        bool GetNativeStainColor(byte chosenStainID, out ByteColor stainColor)
        {
            stainColor = default;
            if(chosenStainID == 0)
            {
                var stainInfo = SGL->StainInfo;
                if(stainInfo == null || stainInfo->DefaultStainIndex == 0)
                    return false;

                chosenStainID = stainInfo->DefaultStainIndex;
            }

            var nativeColor = SharedGroupLayoutInstance.GetObjectStainColorByIndex(chosenStainID);
            if(nativeColor == null)
                return false;

            stainColor = *nativeColor;
            return true;
        }

        static void ApplyToChildInstances(ChildNodeContainer* container, float transparency, ByteColor* stainColor, bool applyTransparency = false, bool applyStain = false)
        {
            foreach(var child in container->Instances)
            {
                var node = child.Value;
                if(node == null || node->Instance == null)
                    continue;

                if(applyTransparency)
                {
                    var primaryGraphics = node->Instance->GetGraphics();
                    ApplyTransparency(primaryGraphics, transparency);

                    var secondaryGraphics = node->Instance->GetGraphics2();
                    if(secondaryGraphics != null && secondaryGraphics != primaryGraphics)
                        ApplyTransparency(secondaryGraphics, transparency);
                }

                if(applyStain)
                    node->Instance->ApplyStain(stainColor);

                if(node->Instance->Id.Type == InstanceType.SharedGroup)
                {
                    var childGroup = (SharedGroupLayoutInstance*)node->Instance;
                    ApplyToChildInstances(&childGroup->Instances, transparency, stainColor, applyTransparency, applyStain);
                }
            }
        }

        static void ApplyTransparency(CSSceneObject* graphics, float transparency)
        {
            var drawObject = (DrawObject*)graphics;
            if(drawObject == null)
                return;

            drawObject->SetTransparency(transparency);
            drawObject->UpdateMaterials();
            drawObject->UpdateCulling();
        }
    }

    private static bool HasChildInstances(SharedGroupLayoutInstance* sgl)
        => (nint)sgl->Instances.Instances.First != (nint)sgl->Instances.Instances.Last;

    public override BrioTransform GetTransform()
    {
        if(!IsValid)
            return Transform;

        return ToBrioTransform(*SGL->GetTransformImpl());
    }

    public override void SetTransform(BrioTransform transform)
    {
        Transform = transform;
        if(!IsValid)
            return;

        IsDirty = true;

        var sglTransform = ToLayoutTransform(transform);

        SGL->SetTransformImpl(&sglTransform);
        placementPending = !IsReady();
        if (!placementPending) SGL->Instances.ApplyTransforms();
    }

    private static BrioTransform ToBrioTransform(CSLayoutTransform transform) => new()
    {
        Position = transform.Translation,
        Rotation = transform.Rotation,
        Scale = transform.Scale
    };
    private static CSLayoutTransform ToLayoutTransform(BrioTransform transform) => new()
    {
        Translation = transform.Position,
        Rotation = transform.Rotation,
        Scale = transform.Scale
    };

    public override void Destroy()
    {
        if(SGL == null) return;
        var owned=SGL; ForgetNative();
        owned->Deinit();
        _sGLService.DestroySGL(owned);
    }

    public void ForgetNative()
    {
        SGL = null;
        modelPartBases.Clear();
    }

    public override void Dispose()
    {
        if(IsValid)
            Destroy();

        ForgetNative();

        GC.SuppressFinalize(this);
    }
}
