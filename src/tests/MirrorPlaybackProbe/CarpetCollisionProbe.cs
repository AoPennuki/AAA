using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using HMSync;
using HMSync.Services;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

internal static unsafe class CarpetCollisionProbe
{
    private const int PoolSize = 2048;
    private static ColliderBox* pool;
    private static int created, removed, peak;
    private static bool checkSupport, removedSupport, invalidLayer;
    private static Vector3 playerPosition;
    private static readonly List<nint> Live = [];

    internal static void Run()
    {
        var vtable = new SceneWrapper.SceneWrapperVirtualTable { AddColliderBox = &AddBox, RemoveCollider = &Remove };
        Scene original = default;
        Scene replacement = default;
        var wrapper = new SceneWrapper { VirtualTable = &vtable, Scene = &original };
        var scenes = new SceneManager { FirstScene = &wrapper };
        var module = new BGCollisionModule { SceneManager = &scenes };
        var game = new GameFramework { BGCollisionModule = &module };
        GameFramework* gameInstance = &game;
        var address = GameFramework.Addresses.Instance;
        nint saved = address.Value;
        pool = (ColliderBox*)NativeMemory.AllocZeroed(PoolSize, (nuint)sizeof(ColliderBox));
        address.Value = (nint)(&gameInstance);

        IFramework.OnUpdateDelegate? update = null;
        var framework = Proxy<IFramework>((method, args) => method switch
        {
            "get_UpdateDelta" => TimeSpan.FromMilliseconds(20),
            "add_Update" => update = (IFramework.OnUpdateDelegate)args[0]!,
            "remove_Update" => update = null,
            _ => null
        });
        var player = Proxy<IPlayerCharacter>((method, _) => method == "get_Position" ? playerPosition : null);
        var objects = Proxy<IObjectTable>((method, _) => method == "get_LocalPlayer" ? player : null);
        var service = new CarpetService(objects, framework, Proxy<IPluginLog>((_, _) => null), new HMSyncConfig());
        try
        {
            service.Initialize();
            Require(service.ShowRings && service.Radius == 1.3f && service.Step == 2.2f && service.Trail == 5 &&
                service.LeadBase == 1f && service.LeadPerSpeed == .25f && service.Pitch == -.05f &&
                service.DropOffset == -.05f, "HMapSync defaults");

            vtable.AddColliderBox = null;
            service.Enable();
            Require(!service.On && update == null, "missing native function refuses enable");
            vtable.AddColliderBox = &AddBox;

            service.DropOffset = -3;
            service.Enable();
            Step(new(12, 50, 20));
            Require(created == 1 && pool[0].Translation == new Vector3(12, 47, 20) &&
                pool[0].Scale == new Vector3(1.3f, .05f, 1.3f), "native static box starts below the actor");
            Step(new(12, 48, 20));
            Require(created == 1, "vertical drop does not grow the trail");
            service.Disable();
            Require(removed == 1 && update == null && original.FirstCollider == null, "disable removes the first box");

            service.ResetToDefaults();
            service.Trail = 1;
            service.Enable();
            checkSupport = true;
            Step(new(0, 20, 0));
            int first = created - 1;
            for (int frame = 1; frame <= 750; frame++)
            {
                Step(new(frame * .16f, 20, 0));
                var framePos = playerPosition;
                Require(Live.Any(p => Covers((ColliderBox*)p, framePos, 1f)), "default forward trail covers the horizontal path at running speed");
            }
            Require(!removedSupport && peak == 2 && created > first + 10,
                "a one-box trail hands off without removing support");
            var leading = ((ColliderBox*)Live[^1])->Translation;
            service.LeadBase = 0;
            service.LeadPerSpeed = 0;
            Step(new(leading.X, 20, leading.Z));
            Require(Live.Count == 1 && !removedSupport, "the spare is reclaimed once the actor leaves the older patch");
            Require(pool[first].Translation == new Vector3(0, 19.95f, 0), "existing boxes never move");
            checkSupport = false;
            service.Disable();

            service.ResetToDefaults();
            service.Radius = 100;
            service.Step = 1;
            service.LeadBase = 0;
            service.LeadPerSpeed = 0;
            service.Trail = int.MaxValue;
            service.Enable();
            checkSupport = true;
            for (int frame = 0; frame <= 160; frame++)
            {
                Step(new(frame * .75f, 20, 0));
                Require(Live.Count <= CarpetService.MaxTrail, "absolute cap under overlapping support pressure");
            }
            Require(peak == CarpetService.MaxTrail && !removedSupport, "a full trail keeps occupied patches");
            int maxReached = peak;
            checkSupport = false;
            service.Disable();

            service.ResetToDefaults();
            service.Enable();
            Step(new(0, 10, 0));
            service.SetPitchUphill();
            Step(new(0, 10, .25f));
            Require(pool[created - 1].Translation.Y == 10.4f && pool[created - 1].Translation.Z > .25f,
                "uphill look-ahead uses lateral movement");
            service.SetPitchDownhill();
            Step(new(0, 10, 0));
            Require(pool[created - 1].Translation.Y == 9.6f && pool[created - 1].Translation.Z < 0,
                "downhill look-ahead follows reversed movement");
            service.SetPitchFlat();
            Require(service.Pitch == -.05f && !invalidLayer, "flat preset and native layer");

            int removalsBeforeReplacement = removed;
            int addsBeforeReplacement = created;
            wrapper.Scene = &replacement;
            Step(playerPosition);
            Require(!service.On && update == null && created == addsBeforeReplacement &&
                removed == removalsBeforeReplacement && replacement.FirstCollider == null,
                "scene replacement does not touch stale boxes or populate the new scene");
            // The game owns the old scene after replacement. The fixture drops its live list.
            Live.Clear();
            service.Enable();
            Step(new(1, 20, 0));
            service.Dispose();
            Require(removed == removalsBeforeReplacement + 1 && replacement.FirstCollider == null && update == null,
                "dispose cleans the current owned scene");

            Console.WriteLine($"Carpet collision SDK PASS: defaults, vertical drop, flat/up/down, strafe, reverse, static boxes, one-box handoff, disable, scene ownership and disposal ({created} allocated, hard cap exercised at {maxReached}).");
        }
        finally
        {
            service.Dispose();
            address.Value = saved;
            NativeMemory.Free(pool);
            Live.Clear();
        }

        void Step(Vector3 position)
        {
            playerPosition = position;
            update?.Invoke(framework);
            if (checkSupport) peak = Math.Max(peak, Live.Count);
        }
    }

    private static T Proxy<T>(Func<string, object?[], object?> call) where T : class
    {
        T proxy = DispatchProxy.Create<T, TestGame.GameProxy>();
        ((TestGame.GameProxy)(object)proxy).Call = (method, args) => call(method.Name, args);
        return proxy;
    }

    [UnmanagedCallersOnly]
    private static ColliderBox* AddBox(SceneWrapper* wrapper, ulong layer, Vector3* position, Vector3* rotation, Vector3* scale)
    {
        if (created == PoolSize) return null;
        invalidLayer |= layer != 1 || *rotation != Vector3.Zero;
        var box = &pool[created++];
        box->Translation = *position;
        box->Scale = *scale;
        Live.Add((nint)box);
        RebuildList(wrapper);
        return box;
    }

    [UnmanagedCallersOnly]
    private static void Remove(SceneWrapper* wrapper, Collider* collider)
    {
        removedSupport |= checkSupport && Covers((ColliderBox*)collider, playerPosition, 1.1f);
        if (Live.Remove((nint)collider)) removed++;
        RebuildList(wrapper);
    }

    private static bool Covers(ColliderBox* box, Vector3 position, float margin)
    {
        var delta = box->Translation - position;
        return MathF.Abs(delta.X) <= box->Scale.X * margin && MathF.Abs(delta.Z) <= box->Scale.Z * margin;
    }

    private static void RebuildList(SceneWrapper* wrapper)
    {
        wrapper->Scene->NumColliders = Live.Count;
        wrapper->Scene->FirstCollider = Live.Count == 0 ? null : (Collider*)Live[0];
        for (int index = 0; index < Live.Count; index++)
        {
            var node = (Node*)Live[index];
            node->NodeLink.Next = index + 1 < Live.Count ? (Node*)Live[index + 1] : null;
        }
    }

    private static void Require(bool value, string scenario)
    {
        if (!value) throw new InvalidOperationException("Carpet collision SDK: " + scenario);
    }
}
