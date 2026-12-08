extern alias AaaKtisis;

using System.Runtime.CompilerServices;
using TimelineRecorder.Timeline;
using EditorState = AaaKtisis::Ktisis.Structs.Env.EnvState;
using EditorFlags = AaaKtisis::Ktisis.Scene.Modules.EnvOverride;
using EditorEdits = AaaKtisis::Ktisis.Scene.Modules.EnvironmentEdits;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class KtisisEnvironmentDriver
{
    internal static WorldEnvironment? ReadEditorOverrides(EditorEdits? edited)
    {
        if (edited is not { } edit || sizeof(EditorState) != 0x2F8) return null;
        var state = edit.State;
        var values = Unsafe.As<EditorState, EnvironmentFields>(ref state).Read();
        var water = edit.Water is { } phase ? new WaterPhaseSettings(phase.X, phase.Y, phase.Z, phase.W) : null;
        var result = new WorldEnvironment(
            edit.Flags.HasFlag(EditorFlags.SkyId) ? values.SkyTextureId : null,
            edit.Flags.HasFlag(EditorFlags.Lighting) ? values.Lighting : null)
        {
            Clouds = edit.Flags.HasFlag(EditorFlags.Clouds) ? values.Clouds : null,
            Fog = edit.Flags.HasFlag(EditorFlags.Fog) ? values.Fog : null,
            Rain = edit.Flags.HasFlag(EditorFlags.Rain) ? values.Rain : null,
            Stars = edit.Flags.HasFlag(EditorFlags.Stars) ? values.Stars : null,
            Particles = edit.Flags.HasFlag(EditorFlags.Dust) ? values.Particles : null,
            Wind = edit.Flags.HasFlag(EditorFlags.Wind) ? values.Wind : null,
            Water = water?.IsValid == true ? water : null,
            IndoorBrightness = edit.IndoorBrightness is { } light && WorldEnvironment.InRange(light, 0, 1) ? light : null,
        };
        return result.HasOverrides ? result : null;
    }
}
