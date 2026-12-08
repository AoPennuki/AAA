// Water clock fields identified in Ktisis WaterRendererEx at ae50257292a700cdc813e0c239ece7ec51df56ac.
// The CN 7.58 water-update routine also reads and writes these same four fields.
#nullable enable
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class KtisisEnvironmentDriver
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct WaterClockFields
    {
        internal float First, Second, Third, Fourth;

        internal readonly WaterPhaseSettings Read() => new(First, Second, Third, Fourth);
        internal void Apply(WaterPhaseSettings value)
        {
            First = value.First;
            Second = value.Second;
            Third = value.Third;
            Fourth = value.Fourth;
        }
    }

    private static WaterClockFields* ReadWaterClocks()
    {
        if (Manager.Addresses.Instance.Value == 0) return null;
        var manager = Manager.Instance();
        return manager == null ? null : (WaterClockFields*)((byte*)(&manager->WaterRenderer) + 0x140);
    }

    private static WaterPhaseSettings? ReadWaterPhase()
    {
        var clocks = ReadWaterClocks();
        if (clocks == null) return null;
        var current = clocks->Read();
        return current.IsValid ? current : null;
    }

    private static void ApplyWaterPhase(WaterPhaseSettings settings)
    {
        var clocks = ReadWaterClocks();
        if (clocks != null) clocks->Apply(settings);
    }
}
