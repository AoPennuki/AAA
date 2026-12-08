// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Text;
using System.Threading;

namespace HMSync.Compatibility;

internal sealed class SceneCreationOverride
{
    internal readonly record struct Options(string? Background, uint? Filter, string? SourceBackground, uint SourceTerritory,
        uint? EffectiveFilter = null)
    {
        internal bool Requested => Background != null || Filter.HasValue;
        internal bool Observe => Requested || EffectiveFilter.HasValue;
        internal uint LoadFilter => Filter.GetValueOrDefault();

        internal bool Owns(SceneArguments incoming) =>
            SourceBackground != null && SourceTerritory != 0 &&
            StringComparer.Ordinal.Equals(incoming.Path, SourceBackground) &&
            incoming.Territory == (LoadFilter == 0 ? SourceTerritory : 0) && incoming.Filter == LoadFilter;

        internal SceneArguments? Target => SourceBackground == null || !Observe ? null :
            new(Background ?? SourceBackground, LoadFilter == 0 ? SourceTerritory : 0, LoadFilter);
    }

    internal readonly record struct SceneArguments(string Path, uint Territory, uint Filter)
    {
        internal bool MatchesActiveLayout(uint pathHash, uint territory, uint filter) =>
            territory == Territory && filter == Filter && pathHash == PathHash();

        internal bool ConflictsWithPrefetch(uint pathHash, uint territory, uint filter) =>
            territory == Territory && filter != Filter && pathHash == PathHash();

        private uint PathHash()
        {
            uint crc = uint.MaxValue;
            foreach (byte value in Encoding.UTF8.GetBytes($"bg/{Path}.lvb"))
            {
                crc ^= value;
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0u);
            }
            return ~crc;
        }
    }

    internal readonly record struct ActiveScene(uint Territory, uint Filter, uint PathHash, uint LayoutTerritory,
        uint LayoutFilter, nint Layout, uint? EffectiveFilter = null)
    {
        internal bool Matches(uint territory, SceneArguments expected) =>
            Layout != 0 && Territory == territory && Filter == expected.Filter &&
            expected.MatchesActiveLayout(PathHash, LayoutTerritory, LayoutFilter);
    }

    internal sealed class Confirmation(uint territory, SceneArguments? delivered, long deadline, uint? effectiveFilter = null)
    {
        private nint readyLayout;

        internal bool? Observe(ActiveScene scene, long now)
        {
            if (now >= deadline) return false;
            if (delivered is not { } expected || !scene.Matches(territory, expected) ||
                (effectiveFilter.HasValue && scene.EffectiveFilter != effectiveFilter))
            {
                readyLayout = 0;
                return null;
            }
            if (readyLayout == scene.Layout) return true;
            readyLayout = scene.Layout;
            return null;
        }
    }

    private sealed class Invocation(Options options)
    {
        internal readonly Options Options = options;
        internal readonly int ThreadId = Environment.CurrentManagedThreadId;
        internal SceneArguments? Delivered;
        internal bool Consumed;
    }

    private Invocation? active;

    internal static (string Background, uint Filter)? VerifiedPathPhase(string stage, bool alternate) => stage switch
    {
        "e3e4" => ("ex2/02_est_e3/evt/e3e4/level/e3e4", alternate ? 133507u : 133506u),
        "u5e2" => ("ex4/04_uvs_u5/evt/u5e2/level/u5e2", alternate ? 265277u : 265276u),
        _ => null
    };

    internal static bool IsVerifiedPathPhase(string background, uint filter)
    {
        string tag = background[(background.LastIndexOf('/') + 1)..];
        return VerifiedPathPhase(tag, false) == (background, filter) ||
            VerifiedPathPhase(tag, true) == (background, filter);
    }

    internal readonly record struct NaturalDispatch(nint Result, bool Prepared, SceneArguments? Delivered);

    internal NaturalDispatch InvokeNatural(Options options, uint nativeFilter, Func<bool> prepare, Func<uint, nint> loadOriginal)
    {
        if (!prepare()) return new(loadOriginal(nativeFilter), false, null);
        if (!options.Requested) return new(loadOriginal(nativeFilter), true, null);

        nint result = 0;
        var delivered = Invoke(options, () => result = loadOriginal(options.LoadFilter));
        return new(result, true, delivered);
    }

    internal SceneArguments? Invoke(Options options, Action loadOriginal)
    {
        var invocation = new Invocation(options);
        if (Interlocked.CompareExchange(ref active, invocation, null) != null)
            throw new InvalidOperationException("An HMapSync scene load is already in progress.");

        try
        {
            loadOriginal();
            return invocation.Delivered;
        }
        finally
        {
            Volatile.Write(ref active, null);
        }
    }

    internal bool TryResolve(SceneArguments incoming, out SceneArguments outgoing, Func<SceneArguments, bool>? prepare = null)
    {
        outgoing = incoming;
        var invocation = Volatile.Read(ref active);
        if (invocation == null || invocation.ThreadId != Environment.CurrentManagedThreadId ||
            invocation.Consumed || invocation.Options.Target is not { } requested || !invocation.Options.Owns(incoming)) return false;

        invocation.Consumed = true;
        // Filter-only requests arrive with the effective key from LoadZone itself.
        // Only path swaps substitute an argument here.
        if (prepare != null && !prepare(requested)) return false;
        outgoing = requested;
        invocation.Delivered = outgoing;
        return true;
    }
}
