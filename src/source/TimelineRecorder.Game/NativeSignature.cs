using System;
using Dalamud.Plugin.Services;

namespace TimelineRecorder.Game;

internal static class NativeSignature
{
    internal static nint Resolve(ISigScanner scanner, string signature, string operation)
    {
        if (scanner.ScanAllText(signature).Length != 1)
            throw new InvalidOperationException($"当前客户端无法唯一识别{operation}接口。");
        // ScanText follows an initial relative call or jump; ScanAllText counts call sites.
        return scanner.ScanText(signature);
    }
}
