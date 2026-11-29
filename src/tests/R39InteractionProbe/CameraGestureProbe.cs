using TimelineRecorder.Ui;
using Owner = TimelineRecorder.Ui.PluginWindow.PointerOwner;

internal static class CameraGestureProbe
{
    internal static void Verify()
    {
        var owner = Owner.None;
        Step(Owner.Viewport, held: true, hit: true);
        Step(Owner.Viewport, held: true, hit: false); // Crossing a panel retains camera ownership.
        Step(Owner.Ui, active: false, held: true, hit: false);
        Step(Owner.Ui, held: true, hit: true); // Still held after focus returns.
        bool focusRelease = Step(Owner.None, held: false, hit: true) && Step(Owner.Viewport, held: true, hit: true);
        Report(focusRelease, "FreeCam focus recovery requires a new press");

        bool uiSequence = Step(Owner.None, held: false, hit: false) &&
            Step(Owner.Ui, held: true, hit: false) && Step(Owner.Ui, held: true, hit: true) &&
            Step(Owner.None, held: false, hit: true);
        Report(uiSequence, "UI-originated drag never takes over the viewport");

        bool popupSequence = Step(Owner.Viewport, held: true, hit: true) &&
            Step(Owner.Ui, held: true, hit: true, modal: true) &&
            Step(Owner.Ui, held: true, hit: true) && Step(Owner.None, held: false, hit: true) &&
            Step(Owner.Viewport, held: true, hit: true);
        Report(popupSequence, "Popup cancellation holds until release");

        bool yield = PluginWindow.ShouldYieldMouseToGame(true, true, true, false) &&
            !PluginWindow.ShouldYieldMouseToGame(true, false, true, false) &&
            !PluginWindow.ShouldYieldMouseToGame(true, true, true, true);
        Report(yield, "Studio yields native mouse capture only for the camera gesture");

        bool Step(Owner expected, bool held, bool hit, bool active = true, bool modal = false)
        {
            owner = PluginWindow.NextFreeCameraPointer(owner, active, held, modal, hit);
            if (owner == expected) return true;
            Environment.ExitCode = 1;
            Console.WriteLine($"FAIL pointer transition: expected {expected}, got {owner}");
            return false;
        }
    }

    private static void Report(bool passed, string observation)
    {
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {observation}");
        if (!passed) Environment.ExitCode = 1;
    }
}
