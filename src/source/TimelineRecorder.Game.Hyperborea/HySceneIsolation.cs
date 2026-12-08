#nullable enable
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Network;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace TimelineRecorder.Game.Hyperborea;

// Restored Hyperborea scene isolation (upstream 1279c624, BSD-3-Clause).
//
// The local scene is detached from the live connection while a HY visit is active:
// outgoing zone traffic is suppressed except the zone heartbeat, which keeps reporting
// the retained origin position, and incoming traffic is filtered down to keep-alive and
// direct-message packets. That is the native behaviour ROOM-UNIFIED removed when it
// folded this module into LocalGameTransport.IsDetached().
//
// Ownership here is HY's own session state. LocalGameTransport keeps its literal meaning
// for the native duty replay and for offline QA, and is not used as the HY gate.
internal sealed unsafe class HySceneIsolation(ISigScanner scanner, IGameInteropProvider interop, IPluginLog log)
    : IDisposable
{
    private const string SendSignature =
        "48 89 5C 24 ?? 48 89 74 24 ?? 4C 89 64 24 ?? 55 41 56 41 57 48 8B EC 48 83 EC 70";
    // CN 7.58 stores the zone heartbeat as `mov dword [rsp+disp8], imm32` followed by `div rcx`.
    // The disp8 form needs five wildcards (disp + imm32); the older four-wildcard form never
    // matched the shipped clients and is kept only as a fallback for a disp32 encoding.
    private const string HeartbeatSignature = "C7 44 24 ?? ?? ?? ?? ?? 48 F7 F1";
    private const string HeartbeatSignatureLegacy = "C7 44 24 ?? ?? ?? ?? 48 F7 F1";
    // Upstream firewall companions: direct-message permission and object interaction.
    private const string DirectMessageSignature = "48 89 5C 24 ?? 57 48 83 EC 20 48 63 FA 41 0F B6 D8";
    private const string InteractSignature = "48 89 5C 24 ?? 48 89 6C 24 ?? 56 48 83 EC 20 48 8B E9 41 0F B6 F0";

    private delegate byte SendPacket(nint connection, nint data, nint length, byte flags);
    private delegate byte IsDirectMessageAllowed(nint a1, int checkType, byte a3, byte a4);
    private delegate nint InteractWithObject(nint a1, nint a2, byte a3);
    internal readonly record struct Profile(ushort Heartbeat, ushort KeepAlive, ushort DirectMessage);
    private sealed record Scene(nint Module, nint Dispatcher, Vector3 Position, float Rotation, Profile Packets);

    // Opcode profiles are per client build; an unknown build must not guess packet layout.
    internal static Profile? ProfileFor(string? version) => version switch
    {
        var value when value is not null && value.StartsWith("2026.11.03.0000.0000", StringComparison.Ordinal)
            => new(872, 169, 146),
        var value when value is not null && value.StartsWith("2026.11.25.0000.0000", StringComparison.Ordinal)
            => new(134, 798, 846),
        _ => null,
    };

    [StructLayout(LayoutKind.Explicit, Size = 0x40)]
    private struct ZoneClientPingPacket
    {
        [FieldOffset(0x2C)] internal Vector3 Position;
        [FieldOffset(0x38)] internal float Rotation;
    }

    private volatile Scene? scene;
    private Hook<PacketDispatcher.Delegates.OnReceivePacket>? receive;
    private Hook<SendPacket>? send;
    private Hook<IsDirectMessageAllowed>? directMessages;
    private Hook<InteractWithObject>? interact;

    internal bool OwnsScene => scene is { } current && receive?.IsEnabled == true && send?.IsEnabled == true &&
        OwnsConnection(current);

    // Read-only readiness probe for the map panel. It deliberately skips the module-wide
    // signature scans (expensive and re-run on every panel frame); Acquire performs them once.
    internal string? CheckAvailability() => OwnsScene ? null : Resolve(scanSignatures: false,
        out _, out _, out _, out _);

    // Validates the client build, the live connection dispatcher and (optionally) the packet entry points.
    private string? Resolve(bool scanSignatures, out nint module, out PacketDispatcher* dispatcher,
        out Profile packets, out nint sendEntry)
    {
        module = 0;
        dispatcher = null;
        packets = default;
        sendEntry = 0;

        var framework = GameFramework.Addresses.Instance.Value == 0 ? null : GameFramework.Instance();
        var version = framework == null ? null : framework->GameVersionString;
        if (ProfileFor(version) is not { } profile)
            return $"当前客户端版本 {version ?? "(未知)"} 缺少已核对的场景接管配置。";
        packets = profile;

        module = ReadModule(out dispatcher);
        if (module == 0 || dispatcher == null || dispatcher->VirtualTable == null)
            return "等待游戏连接的场景接管接口。";
        if (!scanSignatures) return null;

        nint receiveEntry = (nint)dispatcher->VirtualTable->OnReceivePacket;
        if (!IsInGameText(receiveEntry) || !scanner.TryScanText(SendSignature, out sendEntry) ||
            !TryResolveHeartbeat(profile.Heartbeat))
            return "当前客户端的场景接管接口尚未解析。";
        return null;
    }

    private bool TryResolveHeartbeat(ushort heartbeat) =>
        scanner.TryScanText(HeartbeatSignature, out var site) && *(uint*)(site + 4) == heartbeat ||
        scanner.TryScanText(HeartbeatSignatureLegacy, out site) && *(uint*)(site + 4) == heartbeat;

    internal string? Acquire(Vector3 position, float rotation)
    {
        if (OwnsScene)
        {
            scene = scene! with { Position = position, Rotation = rotation };
            return null;
        }
        Dispose();
        if (Resolve(scanSignatures: true, out var module, out var dispatcher, out var packets,
                out var sendEntry) is { } failure)
            return failure;

        try
        {
            nint receiveEntry = (nint)dispatcher->VirtualTable->OnReceivePacket;
            receive = interop.HookFromAddress<PacketDispatcher.Delegates.OnReceivePacket>(receiveEntry, Receive);
            send = interop.HookFromAddress<SendPacket>(sendEntry, Send);
            scene = new(module, (nint)dispatcher, position, rotation, packets);
            send.Enable();
            receive.Enable();
            if (!OwnsScene) throw new InvalidOperationException("Game transport changed during scene acquisition.");
            AttachCompanions();
            log.Information("AAA HY acquired local scene isolation.");
            return null;
        }
        catch (Exception error)
        {
            Dispose();
            log.Warning(error, "AAA HY could not acquire local scene isolation.");
            return "场景接管初始化失败，已撤回接入。";
        }
    }

    // Same firewall companions as upstream Hyperborea. Both are optional: a client that no
    // longer resolves them still gets the packet isolation, only with a logged warning.
    private void AttachCompanions()
    {
        try
        {
            if (scanner.TryScanText(DirectMessageSignature, out var directMessage))
            {
                directMessages = interop.HookFromAddress<IsDirectMessageAllowed>(directMessage, AllowDirectMessage);
                directMessages.Enable();
            }
            else log.Warning("AAA HY could not resolve the direct-message permission entry.");
            if (scanner.TryScanText(InteractSignature, out var interaction))
            {
                interact = interop.HookFromAddress<InteractWithObject>(interaction, BlockInteraction);
                interact.Enable();
            }
            else log.Warning("AAA HY could not resolve the object interaction entry.");
        }
        catch (Exception error)
        {
            log.Warning(error, "AAA HY could not attach the firewall companions.");
        }
    }

    private byte AllowDirectMessage(nint a1, int checkType, byte a3, byte a4)
    {
        if (checkType == 2) return 1;
        var hook = directMessages;
        return hook == null ? (byte)0 : hook.Original(a1, checkType, a3, a4);
    }

    // While the local scene is replaced, the visited objects have no server counterpart.
    private static nint BlockInteraction(nint a1, nint a2, byte a3) => 0;

    // Keeps the retained origin the only position the live connection ever observes.
    internal void UpdateOrigin(Vector3 position, float rotation)
    {
        if (scene is { } current) scene = current with { Position = position, Rotation = rotation };
    }

    private bool IsInGameText(nint address)
    {
        long start = scanner.Module.BaseAddress.ToInt64() + scanner.TextSectionOffset;
        return address >= start && address < start + scanner.TextSectionSize;
    }

    private static nint ReadModule(out PacketDispatcher* dispatcher)
    {
        dispatcher = null;
        if (GameFramework.Addresses.Instance.Value == 0) return 0;
        var game = GameFramework.Instance();
        if (game == null || game->NetworkModuleProxy == null) return 0;
        var module = game->NetworkModuleProxy->NetworkModule;
        if (module == null || module->PacketReceiverCallback == null) return 0;
        dispatcher = &module->PacketReceiverCallback->PacketDispatcher;
        return (nint)module;
    }

    private static bool OwnsConnection(Scene current) =>
        ReadModule(out var dispatcher) == current.Module && (nint)dispatcher == current.Dispatcher;

    private void Receive(PacketDispatcher* dispatcher, uint target, nint data)
    {
        var hook = receive;
        if (hook == null) return;
        var current = scene;
        if (current == null || current.Dispatcher != (nint)dispatcher || !OwnsConnection(current))
        {
            hook.Original(dispatcher, target, data);
            return;
        }
        if (data == 0) return;
        var opcode = *(ushort*)(data + 2);
        if (opcode == current.Packets.KeepAlive || opcode == current.Packets.DirectMessage)
            hook.Original(dispatcher, target, data);
    }

    private byte Send(nint connection, nint data, nint length, byte flags)
    {
        var hook = send;
        if (hook == null) return 0;
        var current = scene;
        if (current == null || !OwnsConnection(current))
            return hook.Original(connection, data, length, flags);
        if (data == 0 || *(ushort*)data != current.Packets.Heartbeat) return 1;
        var packet = (ZoneClientPingPacket*)data;
        var position = packet->Position;
        float rotation = packet->Rotation;
        try
        {
            packet->Position = current.Position;
            packet->Rotation = current.Rotation;
            return hook.Original(connection, data, length, flags);
        }
        finally
        {
            packet->Position = position;
            packet->Rotation = rotation;
        }
    }

    internal void Release()
    {
        if (scene != null) log.Information("AAA HY released local scene isolation.");
        scene = null;
        try { directMessages?.Dispose(); }
        finally
        {
            directMessages = null;
            try { interact?.Dispose(); }
            finally
            {
                interact = null;
                try { receive?.Dispose(); }
                finally
                {
                    receive = null;
                    try { send?.Dispose(); }
                    finally { send = null; }
                }
            }
        }
    }

    public void Dispose() => Release();
}
