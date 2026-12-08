#nullable enable
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace TimelineRecorder.Game;

internal static unsafe class LocalGameTransport
{
    internal static bool IsDetached()
    {
        if (GameFramework.Addresses.Instance.Value == 0) return false;
        return IsDetached(GameFramework.Instance());
    }

    internal static bool IsDetached(GameFramework* game) =>
        game != null && !game->IsNetworkModuleInitialized && (game->NetworkModuleProxy == null ||
            (game->NetworkModuleProxy->NetworkModule == null && game->NetworkModuleProxy->ReceiverCallback == null));
}
