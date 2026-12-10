using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using CSFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace HMSync.Services;

// ============================ GROUND CARPET ============================
// Ported from HCollider (CARPET_HANDOFF.md). A toggle that lets the player walk on surfaces with no
// collision mesh (out-of-bounds roofs, gaps, the void) by laying a short trail of overlapping flat
// collider patches under the player each game tick - dropping a new one ahead of their movement,
// retiring old ones behind. Patches are REAL engine colliders (created via the game's own SceneWrapper
// factory), so the player physically stands and walks on them. Purely client-side; paired with HMS's
// packet filter there is no server desync.
//
// Headline flow: fly in on a mount to altitude, toggle on (first patch spawns at the mount's feet so
// you land naturally), dismount, walk - the carpet extends under you.
//
// Load-bearing design choices (do NOT regress - see the handoff):
//   • Trail of STATIC patches, never a moving disc. Repositioning the floor under you mid-frame makes
//     the physics engine jitter/launch/drop you. Add ahead, retire behind, never move a live one.
//   • Never retire a patch the player is over (check its own horizontal footprint).
//   • Velocity from POSITION DELTA, not facing - captures true movement (strafe/backwalk), unlike
//     GameObject.Rotation.
//   • Forward cap, speed-scaled - bias the patch ahead along actual movement so the leading edge stays
//     in front of the feet (prevents walking off the front edge at speed).
//   • Box patches only (S320c) - the cylinder option wedged the capsule on dismount / mid-air enable /
//     jumps; the box doesn't. Square joins tile cleanly with the speed-scaled forward cap.
//   • Pitch -0.05 = flat - Position.Y is the foot origin; a thin box is centred on its origin, so -0.05
//     puts the top face exactly at foot level. Positive Pitch climbs, negative descends. The FIRST patch
//     uses DropOffset instead (a separate first-only offset for a cinematic drop-in); the rest use Pitch.
//
// HMS-specific improvements over the HCollider original (per the handoff's open items):
//   • Real frame delta (IFramework.UpdateDelta) for velocity/lead instead of the framerate-naive *60.
//   • S320: turned OFF (+ notified) on any HMS-driven zone change via ZoneLoadService.ZoneWillChange
//     (HMS's own lifecycle - LoadZone for /hms load, the load detour for normal teleports, and the
//     leave teardown for /hms stop|leave). Carpet is a map-specific convenience, so it does NOT carry
//     across a zone load: loading into a new zone with a flat trail still active would glide you off
//     the first staircase. Full disable beats clear-and-keep, and re-enabling is a trivial cost.
//     (Driven by HMS, NOT the Dalamud TerritoryChanged event - that fires after the fact and couples
//     the carpet to an external signal it shouldn't own.)
public sealed unsafe class CarpetService
{
    private readonly IObjectTable objectTable;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly HMSyncConfig config;
    private readonly Action<HMSyncConfig>? persistTunables;

    // ---- baked-in defaults (the `/hms carpet` preset) ----
    public bool On { get; private set; }
    public bool ShowRings = true;       // orientation rings on by default (onboarding aid)
    public float Radius = 1.3f;         // patch radius (yalms)
    public float Step = 2.2f;           // drop a new patch after moving this far from the last centre
    public int Trail = 5;               // max live patches
    public float LeadBase = 1.0f;       // forward-cap base offset
    public float LeadPerSpeed = 0.25f;  // additional lead per unit speed (speed-scaled cap)
    // S320c: the WALKING SLOPE. Each ongoing patch sits at footY + Pitch. Flat (level walking) is -0.05 -
    // the thin box's top face exactly at foot level. Positive = uphill (each patch higher, player climbs),
    // negative = downhill. Replaces the old YOffset value + FlatLock checkbox: flat is now a Reset button,
    // with Uphill/Downhill presets at the clearance limit for the default radius/step.
    public float Pitch = DefaultPitch;
    // S320c: Y offset for the FIRST patch only (the one laid on enable). Defaults to feet; can be set well
    // below feet for a cinematic "drop in from altitude" entrance. Every patch AFTER the first follows Pitch.
    public float DropOffset = DefaultPitch;

    public const float DefaultPitch = -0.05f;   // flat: box top face exactly at foot level
    public const float UphillPitch = 0.40f;     // max uphill step clearable at the default radius/step
    public const float DownhillPitch = -0.40f;  // symmetric downhill (kept symmetric for easy backtracking)
    public const float MinRadius = 1.0f;        // below this, strafing can cross the patch edge → falls
    public const float MinStep = 1.0f;          // below this, join spacing lets strafe slip through → falls

    // ---- live tracking ----
    internal const int MaxTrail = 64;
    internal readonly record struct Footprint(Vector3 Center, float Radius);
    private readonly record struct Patch(nint Collider, Footprint Footprint);
    private readonly List<Patch> patches = new();
    private Footprint[] footprints = Array.Empty<Footprint>();
    private nint sceneWrapper;
    private nint scene;
    private Vector3 lastPos;
    private bool havePos;
    private bool subscribed;

    public CarpetService(IObjectTable objectTable, IFramework framework, IPluginLog log, HMSyncConfig config,
        Action<HMSyncConfig>? persistTunables = null)
    {
        this.objectTable = objectTable;
        this.framework = framework;
        this.log = log;
        this.config = config;
        this.persistTunables = persistTunables;
    }

    public Action<string>? StatusReport { get; set; }

    // Optional guard so the carpet goes inert during a zone load/revert teardown window (set by the
    // plugin to ZoneLoadService.IsTransitioning), mirroring NoclipService.TransitionGuard.
    public Func<bool>? TransitionGuard { get; set; }

    public void Initialize()
    {
        LoadTunablesFromConfig();
    }

    // S319: pull persisted tunables into the live fields (called on init).
    private void LoadTunablesFromConfig()
    {
        ShowRings = config.CarpetShowRings;
        Radius = Math.Max(MinRadius, config.CarpetRadius);   // enforce the anti-fall floor even on old configs
        Step = Math.Max(MinStep, config.CarpetStep);
        Trail = config.CarpetTrail;
        LeadBase = config.CarpetLeadBase;
        LeadPerSpeed = config.CarpetLeadPerSpeed;
        Pitch = config.CarpetPitch;
        DropOffset = config.CarpetDropOffset;
    }

    // S319: write the live tunables back to config + save. Called by the UI whenever a control changes.
    public void SaveTunables()
    {
        config.CarpetShowRings = ShowRings;
        config.CarpetRadius = Radius;
        config.CarpetStep = Step;
        config.CarpetTrail = Trail;
        config.CarpetLeadBase = LeadBase;
        config.CarpetLeadPerSpeed = LeadPerSpeed;
        config.CarpetPitch = Pitch;
        config.CarpetDropOffset = DropOffset;
        if (persistTunables != null) persistTunables(config);
        else config.Save();
    }

    // /hms carpet - toggle with the baked-in flat preset. Applies defaults on enable.
    public void Toggle()
    {
        if (On) Disable();
        else Enable();
    }

    public void Enable()
    {
        if (On || !TryBindScene()) return;
        On = true;
        havePos = false;
        if (!subscribed)
        {
            framework.Update += OnFrameworkTick;
            subscribed = true;
        }
        log.Information("[HMSync] Carpet ON (radius=" + Radius.ToString("F1") + " step=" + Step.ToString("F1") + " trail=" + Trail + ").");
        StatusReport?.Invoke("[HMSync] Carpet ON.");
    }

    public void Disable()
    {
        if (!On) return;
        On = false;
        Clear();
        sceneWrapper = 0;
        scene = 0;
        if (subscribed)
        {
            framework.Update -= OnFrameworkTick;
            subscribed = false;
        }
        log.Information("[HMSync] Carpet OFF.");
        StatusReport?.Invoke("[HMSync] Carpet OFF.");
    }

    // Reset every tunable to the baked-in preset and persist.
    public void ResetToDefaults()
    {
        ShowRings = true;
        Radius = 1.3f;
        Step = 2.2f;
        Trail = 5;
        LeadBase = 1.0f;
        LeadPerSpeed = 0.25f;
        Pitch = DefaultPitch;
        DropOffset = DefaultPitch;
        SaveTunables();
    }

    // S320c: pitch presets (the "walk up / walk down without fiddling" crutch) + flat reset. All persist.
    public void SetPitchFlat()     { Pitch = DefaultPitch;  SaveTunables(); }
    public void SetPitchUphill()   { Pitch = UphillPitch;   SaveTunables(); }
    public void SetPitchDownhill() { Pitch = DownhillPitch; SaveTunables(); }
    // S320c: drop-offset reset → back to feet.
    public void ResetDropOffset()  { DropOffset = DefaultPitch; SaveTunables(); }

    // Per-frame: maintain the trail. Static patches, add-ahead / retire-behind. (See class header.)
    private void OnFrameworkTick(IFramework fw)
    {
        if (!On) return;
        if (TransitionGuard != null && TransitionGuard()) return;   // inert during zone load/revert teardown

        var local = objectTable.LocalPlayer;
        if (local is null) return;
        var sw = GetOwnedScene();
        if (sw == null)
        {
            Disable();
            return;
        }

        AdvanceTrail(sw, local.Position, (float)fw.UpdateDelta.TotalSeconds);
    }

    private void AdvanceTrail(SceneWrapper* sw, Vector3 pos, float dt)
    {
        if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z)) return;

        // Scale the forward cap using actual horizontal movement, including strafing and backpedalling.
        // A vertical jump or fall alone does not extend the trail.
        Vector3 velocity = havePos && dt > 1e-4f ? (pos - lastPos) / dt : Vector3.Zero;
        velocity.Y = 0;
        lastPos = pos;
        havePos = true;
        float speed = velocity.Length();

        int limit = Math.Clamp(Trail, 1, MaxTrail);
        bool changed = TrimTrail(sw, pos, limit);
        bool first = patches.Count == 0;
        Vector3 lead = !first && speed > 1e-3f && float.IsFinite(speed)
            ? velocity / speed * (LeadBase + speed * LeadPerSpeed)
            : Vector3.Zero;
        var center = new Vector3(pos.X + lead.X, pos.Y + (first ? DropOffset : Pitch), pos.Z + lead.Z);

        // The first patch is always underfoot. Later patches use the original look-ahead and step.
        // One spare patch allows a handoff while the trailing patch still supports the actor.
        if (first || (speed > 1e-3f && HorizontalDistanceSquared(center, patches[^1].Footprint.Center) > Step * Step))
        {
            int capacity = Math.Min(limit + 1, MaxTrail);
            if (patches.Count < capacity || RemoveOldestUnoccupied(sw, pos))
            {
                changed = true;
                if (!first) center = KeepJoinOverlap(center);
                var collider = CreatePatch(sw, center);
                if (collider != null)
                    patches.Add(new((nint)collider, new(center, Radius)));
                TrimTrail(sw, pos, limit);
            }
        }

        if (changed) PublishFootprints();
    }

    private bool TrimTrail(SceneWrapper* sw, Vector3 pos, int limit)
    {
        bool changed = false;
        while (patches.Count > limit && RemoveOldestUnoccupied(sw, pos))
            changed = true;
        return changed;
    }

    private bool RemoveOldestUnoccupied(SceneWrapper* sw, Vector3 pos)
    {
        // Keep the leading patch even before the actor reaches it.
        for (int i = 0; i < patches.Count - 1; i++)
        {
            var patch = patches[i];
            if (Covers(patch.Footprint, pos)) continue;
            RemoveColliderPtr(sw, (Collider*)patch.Collider);
            patches.RemoveAt(i);
            return true;
        }
        return false;
    }

    private Vector3 KeepJoinOverlap(Vector3 center)
    {
        // On a reversal the closest join might be behind the newest tile.
        var previous = patches[^1].Footprint;
        float nearest = HorizontalDistanceSquared(center, previous.Center);
        for (int i = patches.Count - 2; i >= 0; i--)
        {
            var candidate = patches[i].Footprint;
            float distance = HorizontalDistanceSquared(center, candidate.Center);
            if (distance >= nearest) continue;
            nearest = distance;
            previous = candidate;
        }

        float overlapLimit = previous.Radius + Radius - .05f;
        // Honour deliberately wider spacing. Otherwise prevent the speed-scaled lead from
        // opening a gap between default patches as the actor starts to run.
        if (Step > overlapLimit) return center;
        var delta = center - previous.Center;
        float separation = MathF.Max(MathF.Abs(delta.X), MathF.Abs(delta.Z));
        if (separation <= overlapLimit) return center;
        float fraction = overlapLimit / separation;
        return new(previous.Center.X + delta.X * fraction, center.Y, previous.Center.Z + delta.Z * fraction);
    }

    private static bool Covers(Footprint patch, Vector3 pos)
    {
        var delta = pos - patch.Center;
        float margin = patch.Radius * 1.1f;
        return MathF.Abs(delta.X) <= margin && MathF.Abs(delta.Z) <= margin;
    }

    private static float HorizontalDistanceSquared(Vector3 a, Vector3 b) =>
        Vector2.DistanceSquared(new(a.X, a.Z), new(b.X, b.Z));

    // Standalone HMapSync exposes this command. AAA only edits future patches.
    public void AdjustActiveTileY()
    {
        var sw = GetOwnedScene();
        var local = objectTable.LocalPlayer;
        if (sw == null || local == null || patches.Count == 0) return;
        var old = patches[^1];
        var pos = local.Position;
        if (Covers(old.Footprint, pos)) return;
        var center = new Vector3(old.Footprint.Center.X, pos.Y + Pitch, old.Footprint.Center.Z);
        var replacement = CreatePatch(sw, center);
        if (replacement == null) return;
        RemoveColliderPtr(sw, (Collider*)old.Collider);
        patches[^1] = new((nint)replacement, new(center, Radius));
        PublishFootprints();
    }

    public void Clear()
    {
        var sw = GetOwnedScene();
        if (sw != null)
        {
            foreach (var patch in patches)
                RemoveColliderPtr(sw, (Collider*)patch.Collider);
        }
        patches.Clear();
        PublishFootprints();
        havePos = false;
    }

    internal ReadOnlySpan<Footprint> Footprints => System.Threading.Volatile.Read(ref footprints);

    public int SnapshotCenters(List<Vector3> into)
    {
        into.Clear();
        foreach (var patch in Footprints) into.Add(patch.Center);
        return into.Count;
    }

    private void PublishFootprints()
    {
        var snapshot = new Footprint[patches.Count];
        for (int i = 0; i < snapshot.Length; i++)
            snapshot[i] = patches[i].Footprint;
        System.Threading.Volatile.Write(ref footprints, snapshot);
    }

    // Create one flat box patch at the given centre via the game's OWN factory (SceneWrapper.AddColliderBox).
    // The engine allocates from its per-type pool, inserts into the BVH, and owns teardown - a supported
    // runtime op. Scale = (radius, 0.05 thickness, radius). Returns the live Collider*.
    // S320c: box only. The cylinder option was removed - it stuck the actor on dismount, on mid-air
    // activation, and on some jumps (the rounded collision let the capsule wedge); the box has none of that.
    private bool TryBindScene()
    {
        var sw = GetCurrentScene();
        if (sw == null) return false;
        sceneWrapper = (nint)sw;
        scene = (nint)sw->Scene;
        return true;
    }

    private SceneWrapper* GetOwnedScene()
    {
        if (sceneWrapper == 0) return null;
        var sw = GetCurrentScene();
        return (nint)sw == sceneWrapper && (nint)sw->Scene == scene ? sw : null;
    }

    private static SceneWrapper* GetCurrentScene()
    {
        if (CSFramework.Addresses.Instance.Value == 0) return null;
        var game = CSFramework.Instance();
        var module = game == null ? null : game->BGCollisionModule;
        if (module == null || module->SceneManager == null) return null;
        var sw = module->SceneManager->FirstScene;
        return sw != null && sw->Scene != null && sw->VirtualTable != null &&
            sw->VirtualTable->AddColliderBox != null && sw->VirtualTable->RemoveCollider != null ? sw : null;
    }

    private Collider* CreatePatch(SceneWrapper* sw, Vector3 center)
    {
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z)) return null;
        var pos = center;
        var rot = Vector3.Zero;
        var scl = new Vector3(Radius, 0.05f, Radius);
        ulong lm = 1ul;

        return (Collider*)sw->AddColliderBox(lm, &pos, &rot, &scl);
    }

    // Remove a single collider via the engine, but only if it's still actually in the scene - avoids a
    // double-free if a zone change already reclaimed it.
    private static void RemoveColliderPtr(SceneWrapper* sw, Collider* coll)
    {
        if (coll == null) return;
        bool live = false;
        foreach (var c in sw->Scene->Colliders) if (c == coll) { live = true; break; }
        if (live) sw->RemoveCollider(coll);
    }

    public void Dispose() => Disable();
}
