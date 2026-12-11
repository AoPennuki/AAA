using System.Numerics;
using System.Reflection.PortableExecutable;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using TimelineRecorder.Game.Camera.NativeControl;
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

        double fast = AaaCameraInput.AdvanceWheelSpeed(0, 42);
        double slow = AaaCameraInput.AdvanceWheelSpeed(0, -42);
        if (AaaCameraInput.WheelSpeed(fast) <= 40 || AaaCameraInput.WheelSpeed(slow) >= .1f ||
            AaaCameraInput.WheelSpeed(AaaCameraInput.AdvanceWheelSpeed(fast, -42)) != 2f ||
            !float.IsFinite(AaaCameraInput.WheelSpeed(AaaCameraInput.AdvanceWheelSpeed(0, int.MaxValue), true)))
            throw new InvalidOperationException("Viewport wheel must move beyond the old limits and stay reversible.");
        Console.WriteLine("PASS free camera wheel exceeds both old speed limits and remains reversible");
        bool yield = PluginWindow.ShouldYieldMouseToGame(true, true, true, false) &&
            !PluginWindow.ShouldYieldMouseToGame(true, false, true, false) &&
            !PluginWindow.ShouldYieldMouseToGame(true, true, true, true);
        Report(yield, "Studio yields native mouse capture only for the camera gesture");
        VerifyHiddenHud();

        bool Step(Owner expected, bool held, bool hit, bool active = true, bool modal = false)
        {
            owner = PluginWindow.NextFreeCameraPointer(owner, active, held, modal, hit);
            if (owner == expected) return true;
            Environment.ExitCode = 1;
            Console.WriteLine($"FAIL pointer transition: expected {expected}, got {owner}");
            return false;
        }
    }

    private static void VerifyHiddenHud()
    {
        var camera = new CameraHandoffProbe.Camera();
        using var director = CameraHandoffProbe.Create(camera);
        var window = new PluginWindow(director, null!);
        camera.SetFreeCameraEnabled(true);
        window.SetInterfaceVisible(false);
        window.OnHostUiHidden();
        Sample(held: false);
        Sample(held: true);
        var cursor = new CursorInputData { DeltaX = 14, DeltaY = -5 };
        var turn = AaaCameraInput.ReadViewportMouse(cursor, MouseButtonFlags.RBUTTON, window.OwnsFreeCameraDrag, out _);
        camera.TryRead(out var pose);
        var original = pose.Position;
        AaaCameraInput.Step(pose, Vector3.UnitZ, turn, 2, camera.LastFreeCameraDelta);
        Report(camera.LastFreeCameraDelta > 0 && pose.Position != original && turn != Vector2.Zero &&
            pose.HorizontalRotation != 0 && pose.VerticalRotation != 0, "Hidden HUD permits mouse turning and keyboard travel");
        Sample(held: true, focus: false);
        bool focusLost = !window.OwnsFreeCameraDrag && camera.LastFreeCameraDelta == 0;
        Sample(held: true);
        bool releaseRequired = !window.OwnsFreeCameraDrag;
        Sample(held: false);
        Sample(held: true);
        Report(focusLost && releaseRequired && window.OwnsFreeCameraDrag, "Hidden HUD cancels drag on Alt+Tab and resumes on a new press");
        Sample(held: true, typing: true);
        Report(!window.OwnsFreeCameraDrag && camera.LastFreeCameraDelta == 0, "Hidden HUD respects native text entry");
        Sample(held: false);
        Sample(held: true, pointerOnGameUi: true);
        Report(!window.OwnsFreeCameraDrag && camera.LastFreeCameraDelta > 0, "Visible game UI owns clicks while WASD remains active");

        Sample(held: true);
        Report(!window.OwnsFreeCameraDrag, "Native UI drags keep ownership after the pointer crosses into the viewport");
        Sample(held: false);
        Sample(held: true);
        Report(window.OwnsFreeCameraDrag, "A fresh scene press restores free camera drag");

        director.CameraTimeline.Keyframes.AddRange([
            new() { Time = 0, Position = new(1, 2, 3), LookAt = new(1, 2, 5), Fov = .7f, Distance = 2 },
            new() { Time = 1, Position = new(2, 2, 3), LookAt = new(2, 2, 5), Fov = .7f, Distance = 2 }
        ]);
        director.PlayCamera();
        Sample(held: false);
        Sample(held: true);
        Report(director.IsCameraPlaying && !camera.IsFreeCameraEnabled && !window.OwnsFreeCameraDrag && !director.AllowFreeCamKeyboardInput,
            "Hidden input leaves the timeline in control");
        director.PausePlaybackAndResetAnimations();
        Sample(held: false);
        Sample(held: true);
        Report(camera.IsFreeCameraEnabled && window.OwnsFreeCameraDrag, "Timeline release restores hidden-HUD free camera");
        camera.SetFreeCameraEnabled(false);
        Sample(held: true);
        Report(!window.OwnsFreeCameraDrag && !director.AllowFreeCamKeyboardInput && !camera.IsFreeCameraEnabled,
            "Explicitly disabling free camera takes effect with HUD hidden");

        void Sample(bool held, bool focus = true, bool typing = false, bool pointerOnGameUi = false)
        {
            window.RouteHiddenFreeCameraInput(focus, held, typing, pointerOnGameUi);
            director.Update(1f / 60f);
        }
    }

    internal static void VerifyClientImage(string clientImage)
    {
        using var stream = File.OpenRead(clientImage);
        using var image = new PEReader(stream);
        var section = image.PEHeaders.SectionHeaders.Single(section => section.Name == ".text");
        byte[] text = image.GetSectionData(section.VirtualAddress).GetContent().ToArray();
        Report(AaaCameraScene.SupportsCameraLayout(), "Loaded SDK scene and renderer layouts");
        bool found = AaaCameraScene.TryLocateRenderer(text, out int update, out int load);
        Report(found, $"Installed client renderer, update RVA 0x{section.VirtualAddress + update:X}, matrix load RVA 0x{section.VirtualAddress + load:X} ({clientImage})");
        if (!found) return;
        text[load + 0x1F] ^= 0xFF;
        Report(!AaaCameraScene.TryLocateRenderer(text, out _, out _), "Rejects changed native view-matrix copy");
        text[load + 0x1F] ^= 0xFF;
        text.AsSpan(update, 48).CopyTo(text.AsSpan(text.Length - 48));
        Report(!AaaCameraScene.TryLocateRenderer(text, out _, out _), "Rejects ambiguous scene updater");
        Report(!AaaCameraScene.TryLocateRenderer(text.AsSpan(update, 48), out _, out _), "Rejects truncated native scene updater");
    }

    private static void Report(bool passed, string observation)
    {
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {observation}");
        if (!passed) Environment.ExitCode = 1;
    }
}
