// SPDX-License-Identifier: AGPL-3.0-only
using System;

namespace HMSync.Compatibility;

internal static class Cn758RuntimeGate
{
    internal static void RequireVerifiedRuntime()
    {
        // The upstream constructor installs native hooks and starts relay-related services.
        // Keep the complete constructor compiled, while blocking activation of this candidate.
        throw new InvalidOperationException(
            "This HMapSync CN 7.58 build is for source and SDK verification. Native runtime verification is pending.");
    }
}
