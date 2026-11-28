using System;
using System.Threading;
using Dalamud.Plugin.Services;

namespace TimelineRecorder.Game.Camera.NativeControl;

internal sealed unsafe class AaaCharacterMovementLock
{
    // On CN 7.58 the camera movement state has a native suspension count
    // immediately after the float referenced by this RIP-relative load.
    private const string MovementStateReference = "F3 0F 10 05 ?? ?? ?? ?? 0F 2E C7";
    private nint counter;
    private nint acquired;

    internal bool TryAcquire(ISigScanner scanner)
    {
        if (counter == 0)
        {
            if (!scanner.TryGetStaticAddressFromSig(MovementStateReference, out var state) || state == 0) return false;
            var candidate = state + sizeof(float);
            var data = scanner.Module.BaseAddress + (nint)scanner.DataSectionOffset;
            if (candidate < data || candidate > data + (nint)scanner.DataSectionSize - sizeof(int) ||
                (candidate & (sizeof(int) - 1)) != 0) return false;
            counter = candidate;
        }
        return TryAcquire(counter);
    }

    internal bool TryAcquire(nint address)
    {
        if (acquired != 0) return acquired == address;
        if (address == 0) return false;
        ref int count = ref *(int*)address;
        while (true)
        {
            int current = Volatile.Read(ref count);
            if (current < 0 || current == int.MaxValue) return false;
            if (Interlocked.CompareExchange(ref count, current + 1, current) != current) continue;
            acquired = address;
            return true;
        }
    }

    internal void Release()
    {
        nint address = acquired;
        acquired = 0;
        if (address == 0) return;
        ref int count = ref *(int*)address;
        while (true)
        {
            int current = Volatile.Read(ref count);
            if (current <= 0 || Interlocked.CompareExchange(ref count, current - 1, current) == current) return;
        }
    }
}
