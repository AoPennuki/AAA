using System.Diagnostics;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Mirror;
using TimelineRecorder.Recording;

internal static class RoomActorDragProbe
{
    internal static void Run(Uri? loopback)
    {
        const string layout = "qa/actor-drag.lvb";
        const string variable = "AAA_MIRROR_LOOPBACK_TEST";
        bool embedded = typeof(AaaMirrorRuntime).Assembly.GetManifestResourceInfo("AAA.MirrorRelayEndpoint") != null;
        if ((loopback == null) != embedded || loopback is { IsLoopback: false })
            throw new InvalidOperationException("Use a matching public build or an isolated loopback relay.");
        string? oldEndpoint = Environment.GetEnvironmentVariable(variable);
        var a = new TestGame { ModelsReady = true, NetworkFixture = true };
        var b = new TestGame { ModelsReady = true, NetworkFixture = true };
        using var hostEditor = a.CreateEditor();
        using var guestEditor = b.CreateEditor();
        a.AttachScene(hostEditor);
        b.AttachScene(guestEditor);
        AddSource(a, hostEditor, 81, "A");
        AddSource(b, guestEditor, 82, "B");
        using var proxy = loopback != null ? new NetworkDropProxy(loopback) : null;
        AaaMirrorRuntime host, guest;
        try
        {
            Environment.SetEnvironmentVariable(variable, loopback?.AbsoluteUri);
            host = new(hostEditor, TestGame.CreateLog(), () => "Drag host", id => id == 42);
            Environment.SetEnvironmentVariable(variable, proxy?.Endpoint.AbsoluteUri);
            guest = new(guestEditor, TestGame.CreateLog(), () => "Drag guest", id => id == 42);
        }
        finally { Environment.SetEnvironmentVariable(variable, oldEndpoint); }

        void Both()
        {
            host.Advance(layout, _ => false);
            guest.Advance(layout, _ => false);
        }
        void HostOnly() => host.Advance(layout, _ => false);
        try
        {
            host.Create();
            Wait(() => host.Snapshot.Invitation != null, Both, "host created room");
            guest.Join(host.Snapshot.Invitation!);
            Wait(() => Editable(host, hostEditor, "B") != null && Editable(guest, guestEditor, "A") != null,
                Both, "each editor can move the other member's virtual actor");
            var remoteA = Editable(guest, guestEditor, "A")!;
            var remoteB = Editable(host, hostEditor, "B")!;
            var aRole = guest.Snapshot.Roster.Roles.Single(r => r.Name == "A").Id;
            guest.EditRoot(remoteA, "position", Pos(10));
            guest.Advance(layout, _ => false);
            Wait(() => a.Roots[81] == Pos(10), HostOnly, "first drag reached the source before the guest's next UI frame");
            if (guest.ReadRootEditState(remoteA)!.Position == Pos(10)) throw new Exception("Expected an older UI sample.");
            // One UI frame can enqueue the final mouse delta before it observes its own preceding write.
            for (int x = 11; x <= 20; x++) guest.EditRoot(remoteA, "position", Pos(x));
            a.Rotations[81] = .75f;
            Wait(() => a.Roots[81] == Pos(20) && guest.ReadRootEditState(remoteA) is { Position.X: 20, Yaw: .75f } &&
                b.Roots[remoteA.Binding.GameObjectId] == Pos(20), Both, "last guest position and independent source yaw converge",
                () => $"expected X=20, source={a.Roots[81].X}, guest={guest.ReadRootEditState(remoteA)?.Position.X}");

            host.EditRoot(remoteB, "yaw", .25f);
            host.Advance(layout, _ => false);
            Wait(() => b.Rotations[82] == .25f, () => guest.Advance(layout, _ => false), "first host yaw reached the guest's source");
            host.EditRoot(remoteB, "yaw", -.5f);
            host.EditRoot(remoteB, "position", Pos(25));
            Wait(() => b.Rotations[82] == -.5f && b.Roots[82] == Pos(25) &&
                host.ReadRootEditState(remoteB) is { Position.X: 25, Yaw: -.5f },
                Both, "host can continue a yaw drag and change position independently");

            guest.EditRoot(remoteA, "position", Pos(31));
            guest.Advance(layout, _ => false);
            Wait(() => a.Roots[81] == Pos(31), HostOnly, "first edit confirmed before a competing source movement");
            a.Roots[81] = Pos(91);
            Wait(() => host.ReadReceivedActor(aRole)?.Data.GetProperty("root").GetProperty("position")
                .GetProperty("x").GetSingle() == 91, HostOnly, "room accepted a newer source position");
            guest.EditRoot(remoteA, "position", Pos(32));
            Wait(() => guest.ReadRootEditState(remoteA)?.Position == Pos(91), Both, "competing source position wins over the old drag");
            Hold(() => a.Roots[81] == Pos(91), Both, "old input never reappears after the conflict");
            guest.EditRoot(remoteA, "position", Pos(93));
            Wait(() => a.Roots[81] == Pos(93) && guest.ReadRootEditState(remoteA)?.Position == Pos(93),
                Both, "new input using the observed position still works");

            guest.EditRoot(remoteA, "position", Pos(41));
            guest.Advance(layout, _ => false);
            Wait(() => a.Roots[81] == Pos(41), HostOnly, "accepted root before layout loss");
            guest.EditRoot(remoteA, "position", Pos(42));
            guest.Advance(null, _ => false);
            Wait(() => guest.ReadRootEditState(remoteA)?.Position == Pos(41), Both, "layout return shows the confirmed position");
            Hold(() => a.Roots[81] == Pos(41), Both, "draft from the previous layout was discarded");

            if (proxy != null)
            {
                int held = proxy.HeldClientWrites;
                proxy.HoldClientWrites(true);
                guest.EditRoot(remoteA, "position", Pos(51));
                Wait(() => proxy.HeldClientWrites > held, Both, "guest upload physically held by the loopback proxy");
                for (int x = 52; x <= 60; x++)
                {
                    guest.EditRoot(remoteA, "position", Pos(x));
                    Both();
                    Thread.Sleep(6);
                }
                if (a.Roots[81] != Pos(41)) throw new Exception("An unsent draft changed the source.");
                proxy.HoldClientWrites(false);
                Wait(() => a.Roots[81] == Pos(60) && guest.ReadRootEditState(remoteA)?.Position == Pos(60),
                    Both, "releasing the stalled upload preserves the final mouse position");
            }
            if (hostEditor.ActorWorkspaceEntries.Single(row => row.DisplayName == "A").RootTimeline.Keyframes.Count != 0 ||
                guestEditor.ActorWorkspaceEntries.Single(row => row.DisplayName == "B").RootTimeline.Keyframes.Count != 0)
                throw new Exception("A live drag modified authored animation.");
            Console.WriteLine("PASS live drags left both actors' root keyframes intact");
        }
        finally { proxy?.HoldClientWrites(false); guest.ShutdownOnFramework(); host.ShutdownOnFramework(); }

        static Vector3 Pos(float x) => new(x, 2, 3);
        static void AddSource(TestGame game, TimelineController editor, ushort id, string name)
        {
            game.OwnForNetworkTest(id);
            game.Roots[id] = Pos(id);
            game.Rotations[id] = .1f;
            editor.AddActorWorkspaceEntry(new() { GameObjectId = id, ObjectIndex = id, Name = name });
        }
        static TimelineActorEntity? Editable(AaaMirrorRuntime client, TimelineController editor, string name) =>
            editor.ActorWorkspaceEntries.FirstOrDefault(a => a.DisplayName == name && client.ReadRootEditState(a) != null);
    }

    private static void Wait(Func<bool> success, Action step, string label, Func<string>? detail = null)
    {
        var watch = Stopwatch.StartNew();
        while (!success())
        {
            step();
            if (watch.Elapsed.TotalSeconds > 18) throw new TimeoutException(label + " " + detail?.Invoke());
            Thread.Sleep(8);
        }
        Console.WriteLine("PASS " + label);
    }

    private static void Hold(Func<bool> valid, Action step, string label)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalMilliseconds < 1050)
        {
            step();
            if (!valid()) throw new InvalidOperationException(label);
            Thread.Sleep(8);
        }
        Console.WriteLine("PASS " + label);
    }
}
