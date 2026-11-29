#nullable enable
using System;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private void DrawAdvancedLightSettings(SceneObjectEntry entry, SceneObjectFrame frame, Action<bool> collectEdit)
    {
        if (!UiLayout.Tree(UiText.T("衰减与阴影", "Falloff and Shadows", "減衰と影"))) return;
        ImGui.BeginDisabled(controller.IsRoomSceneReplica(entry));
        try
        {
            var original = frame.LightSettings ?? new();
            var settings = original;
            if (ImGui.BeginCombo(UiText.T("距离衰减", "Distance Falloff", "距離減衰"), Label(settings.Falloff)))
            {
                foreach (var mode in Enum.GetValues<SceneLightFalloff>())
                    if (Edited(ImGui.Selectable(Label(mode), mode == settings.Falloff)))
                        settings = settings with { Falloff = mode };
                ImGui.EndCombo();
            }
            float factor = settings.FalloffFactor;
            if (Edited(ImGui.DragFloat(UiText.T("衰减系数", "Falloff Factor", "減衰係数"), ref factor, .05f, 0, 100)))
                settings = settings with { FalloffFactor = Math.Clamp(factor, 0, 100) };
            if (entry.Kind == SceneObjectKind.SpotLight)
            {
                float angular = settings.AngularFalloff;
                if (Edited(ImGui.DragFloat(UiText.T("光束边缘衰减", "Angular Falloff", "角度減衰"), ref angular, .1f, 0, 179)))
                    settings = settings with { AngularFalloff = Math.Clamp(angular, 0, 179) };
            }

            settings = settings with
            {
                Reflections = Toggle(UiText.T("高光反射", "Specular Reflections", "鏡面反射"), settings.Reflections),
                DynamicShadows = Toggle(UiText.T("动态阴影", "Dynamic Shadows", "動的シャドウ"), settings.DynamicShadows),
                CharacterShadows = Toggle(UiText.T("角色阴影", "Character Shadows", "キャラクターの影"), settings.CharacterShadows),
                ObjectShadows = Toggle(UiText.T("场景物体阴影", "Object Shadows", "オブジェクトの影"), settings.ObjectShadows),
            };
            float characterRange = settings.CharacterShadowRange;
            if (Edited(ImGui.DragFloat(UiText.T("角色阴影距离", "Character Shadow Range", "キャラクターの影の距離"), ref characterRange, .1f, 0, 1000)))
                settings = settings with { CharacterShadowRange = Math.Clamp(characterRange, 0, 1000) };
            float near = settings.ShadowNear;
            if (Edited(ImGui.DragFloat(UiText.T("阴影近平面", "Shadow Near Plane", "影のニア平面"), ref near, .01f, .01f, 999.99f)))
                settings = settings with { ShadowNear = Math.Clamp(near, .01f, 999.99f) };
            bool autoFar = !settings.ShadowFar.HasValue;
            if (Edited(ImGui.Checkbox(UiText.T("阴影远平面跟随范围", "Shadow Far Plane Follows Range", "影のファー平面を範囲に連動"), ref autoFar)))
                settings = settings with { ShadowFar = autoFar ? null : Math.Max(frame.LightRange, settings.ShadowNear + .01f) };
            if (settings.ShadowFar is { } far)
            {
                Edited(ImGui.DragFloat(UiText.T("阴影远平面", "Shadow Far Plane", "影のファー平面"), ref far, .1f, settings.ShadowNear + .01f, 1000));
                settings = settings with { ShadowFar = Math.Clamp(far, settings.ShadowNear + .01f, 1000) };
            }
            if (settings != original && settings.IsValid) frame.LightSettings = settings;
        }
        finally
        {
            ImGui.EndDisabled();
            ImGui.TreePop();
        }

        bool Edited(bool changed)
        {
            collectEdit(changed);
            return changed;
        }
        bool Toggle(string label, bool value)
        {
            Edited(ImGui.Checkbox(label, ref value));
            return value;
        }
        static string Label(SceneLightFalloff mode) => mode switch
        {
            SceneLightFalloff.Linear => UiText.T("线性", "Linear", "線形"),
            SceneLightFalloff.Cubic => UiText.T("三次", "Cubic", "三次"),
            _ => UiText.T("二次", "Quadratic", "二次")
        };
    }
}
