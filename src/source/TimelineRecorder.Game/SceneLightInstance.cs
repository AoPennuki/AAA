#nullable enable
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using InteropGenerator.Runtime;
using TimelineRecorder.Timeline;
using NativeLight = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Light;
using NativeTransform = FFXIVClientStructs.FFXIV.Client.Graphics.Transform;

namespace TimelineRecorder.Game;

// Uses the SDK Light ABI and Brio LightingService's create/update/cleanup order.
internal sealed unsafe class SceneLightInstance
{
    private NativeLight* light;
    private readonly LightFlags originalFlags;
    private readonly float originalAngularFalloff, originalCharacterShadowRange;
    internal nint Address => (nint)light;

    internal SceneLightInstance(SceneObjectKind kind)
    {
        if (NativeLight.Addresses.Create.Value == 0) return;
        var shape = kind == SceneObjectKind.SpotLight ? LightShape.SpotLight : LightShape.PointLight;
        light = NativeLight.Create(shape, default(CStringPointer), null);
        if (light == null) return;
        var render = light->RenderLight;
        if (render == null)
        {
            Dispose();
            return;
        }
        render->LightShape = shape;
        render->Transform = (NativeTransform*)&light->Position;
        render->FalloffType = LightFalloffType.Quadratic;
        render->FalloffFactor = 1;
        render->ShadowPlaneNear = .01f;
        originalFlags = render->LightFlags;
        originalAngularFalloff = render->AngularFalloffDegrees;
        originalCharacterShadowRange = render->CharacterShadowRange;
    }

    internal bool Apply(SceneObjectFrame frame)
    {
        if (light == null || light->RenderLight == null) return false;
        var render = light->RenderLight;
        light->Position = frame.Value.Position;
        light->Rotation = frame.Value.Rotation;
        light->Scale = Vector3.One;
        light->DrawObject.IsVisible = frame.Visible;
        var color = frame.Value.Color;
        render->Color = Vector3.Clamp(new(color.X, color.Y, color.Z), Vector3.Zero, new Vector3(10));
        render->Intensity = frame.Visible ? frame.LightIntensity : 0;
        render->Range = frame.LightRange;
        render->SpotLightAngleDegrees = frame.LightAngle;
        var settings = frame.LightSettings;
        render->FalloffType = (LightFalloffType)(settings?.Falloff ?? SceneLightFalloff.Quadratic);
        render->FalloffFactor = settings?.FalloffFactor ?? 1;
        render->AngularFalloffDegrees = settings?.AngularFalloff ?? originalAngularFalloff;
        render->CharacterShadowRange = settings?.CharacterShadowRange ?? originalCharacterShadowRange;
        render->ShadowPlaneNear = settings?.ShadowNear ?? .01f;
        render->ShadowPlaneFar = settings == null ? frame.LightRange :
            settings.ShadowFar ?? System.Math.Max(frame.LightRange, settings.ShadowNear + .01f);
        const LightFlags mask = LightFlags.SpecularHighlights | LightFlags.DynamicShadows |
            LightFlags.CharacterShadows | LightFlags.ObjectShadows;
        var flags = settings == null ? originalFlags :
            (settings.Reflections ? LightFlags.SpecularHighlights : 0) |
            (settings.DynamicShadows ? LightFlags.DynamicShadows : 0) |
            (settings.CharacterShadows ? LightFlags.CharacterShadows : 0) |
            (settings.ObjectShadows ? LightFlags.ObjectShadows : 0);
        render->LightFlags = (render->LightFlags & ~mask) | (flags & mask);
        light->UpdateTransforms(false);
        light->UpdateCulling();
        light->UpdateMaterials();
        return true;
    }

    internal void Read(SceneObjectFrame frame)
    {
        if (light == null || light->RenderLight == null) return;
        var value = frame.Value;
        value.Position = light->Position;
        value.Rotation = light->Rotation;
        value.Color = new Vector4((Vector3)light->RenderLight->Color, 1);
        frame.Value = value;
        frame.Visible = light->DrawObject.IsVisible;
        frame.LightRange = light->RenderLight->Range;
        frame.LightAngle = light->RenderLight->SpotLightAngleDegrees;
        if (frame.Visible) frame.LightIntensity = light->RenderLight->Intensity;
    }

    internal void ForgetNative() => light = null;

    internal void Dispose()
    {
        var owned = light;
        light = null;
        if (owned == null) return;
        owned->CleanupRender();
        owned->Dtor(1);
    }
}
