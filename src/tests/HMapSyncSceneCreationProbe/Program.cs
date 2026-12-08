using HMSync.Compatibility;
using System.Reflection.PortableExecutable;

if (args.Length != 1) throw new ArgumentException("Pass the installed ffxiv_dx11.exe path.");
using var image = File.OpenRead(args[0]);
Check(Cn758SceneEntries.VerifyImage(image), "The installed CN image verifies the scene and prefetch entry points");
image.Position = 0;
using var pe = new PEReader(image, PEStreamOptions.LeaveOpen);
var text = pe.PEHeaders.SectionHeaders.Single(section => section.Name == ".text");
var bytes = pe.GetSectionData(text.VirtualAddress).GetContent().ToArray();
Check(Cn758SceneEntries.TryResolveText(bytes, text.VirtualAddress, out var rvas), "Resolve using the native instruction layout.");
int entry = rvas.CreateScene - text.VirtualAddress;
bytes[entry] ^= 0x01;
Check(!Cn758SceneEntries.TryResolveText(bytes, text.VirtualAddress, out _), "A changed CreateScene prologue blocks the hook pair");
bytes[entry] ^= 0x01;
int caller = rvas.LoadZone + 0x169 - text.VirtualAddress;
foreach (int rva in new[] { rvas.LoadZone + 0x28, rvas.LoadZone + 0x15F,
    rvas.LoadZone + 0x174, rvas.LoadZone - 0xD8D })
{
    int offset = rva - text.VirtualAddress;
    bytes[offset] ^= 0x01;
    Check(!Cn758SceneEntries.TryResolveText(bytes, text.VirtualAddress, out _), $"A changed native filter path is rejected at 0x{rva:X}");
    bytes[offset] ^= 0x01;
}
bytes[caller + 1] ^= 0x01;
Check(!Cn758SceneEntries.TryResolveText(bytes, text.VirtualAddress, out _), "The LoadZone relative call must reach the same CreateScene entry");
bytes[caller + 1] ^= 0x01;
int unload = rvas.UnloadPrefetch - text.VirtualAddress;
bytes[unload + 0x21] ^= 0x01;
Check(!Cn758SceneEntries.TryResolveText(bytes, text.VirtualAddress, out _), "A patch inside the native prefetch wrapper is rejected");
Check(!Cn758SceneEntries.TryResolveCurrent(out _), "The verifier rejects the probe host process");

var seam = new SceneCreationOverride();
var native = new SceneCreationOverride.SceneArguments("ex5/01_xkt_x6/twn/x6t1/level/x6t1", 1186, 276487);
const string stage = "ex2/02_est_e3/evt/e3e4/level/e3e4";
const uint battleFilter = 280670;
const uint solutionNinePathHash = 0x805FEDB0;
var plain = native with { Filter = 0 };
var battle = native with { Territory = 0, Filter = battleFilter };
var cast = new SceneCreationOverride.Options(null, battleFilter, native.Path, native.Territory);
var swap = new SceneCreationOverride.Options(stage, null, native.Path, native.Territory);

Check(!seam.TryResolve(native, out var baseline) && baseline == native, "Ordinary game load is untouched");
Check(cast.LoadFilter == battleFilter && swap.LoadFilter == 0, "LoadZone receives the requested native key only for filter loads");
Check(seam.Invoke(cast, () =>
{
    Check(!seam.TryResolve(plain, out var unrelated) && unrelated == plain, "An unkeyed callback does not consume a keyed request");
    var otherPath = battle with { Path = stage };
    Check(!seam.TryResolve(otherPath, out var other) && other == otherPath, "An unrelated background cannot consume a matching key");
    Check(seam.TryResolve(battle, out var accepted) && accepted == battle, "The expected native key reaches CreateScene Original unchanged");
    Check(!seam.TryResolve(battle, out var repeated) && repeated == battle, "A second callback keeps native arguments");
}) == battle, "Filter load records the exact native arguments");

Check(seam.Invoke(swap, () =>
{
    bool otherThreadConsumed = true;
    var otherThread = new Thread(() => otherThreadConsumed = seam.TryResolve(plain, out _));
    otherThread.Start();
    otherThread.Join();
    Check(!otherThreadConsumed, "A different thread cannot consume the scene arguments");
    Check(!seam.TryResolve(plain with { Territory = 1213 }, out _), "A different donor cannot consume a background swap");
    Check(seam.TryResolve(plain, out var changed) && changed == plain with { Path = stage },
        "Path swap preserves the donor territory and filter");
}) == plain with { Path = stage }, "Path swap records the final native arguments");

Check(seam.Invoke(swap, () => { }) == null, "Missing callback does not claim the requested stage");
Check(!seam.TryResolve(native, out var afterCacheHit) && afterCacheHit == native,
    "A cached load cannot change the following native scene");

bool originalAborted = false;
try { seam.Invoke(swap, () => throw new IOException("Test aborted native dispatch")); }
catch (IOException) { originalAborted = true; }
Check(originalAborted, "Native dispatch exceptions propagate to the caller");
Check(!seam.TryResolve(native, out var afterAbort) && afterAbort == native, "An aborted load cannot leak an override");

Check(seam.Invoke(swap, () =>
{
    bool rejected = false;
    try { seam.Invoke(cast, () => { }); }
    catch (InvalidOperationException) { rejected = true; }
    Check(rejected, "A nested override cannot replace the active load");
    Check(seam.TryResolve(plain, out var changed) && changed.Path == stage, "Nested rejection retains the outer request");
}).HasValue, "Outer request completes after nested rejection");

Check(seam.Invoke(default, () => Check(!seam.TryResolve(native, out var restored) && restored == native,
    "Restore with native arguments")) == null, "Plain loads remain unmodified");

Check(battle.MatchesActiveLayout(solutionNinePathHash, 0, battleFilter), "Active layout matches the delivered arguments");
Check(!battle.MatchesActiveLayout(solutionNinePathHash, 0, 276487), "Promoted prefetch with another filter is rejected");
Check(!battle.MatchesActiveLayout(solutionNinePathHash, 1186, battleFilter), "Active layout with the wrong territory is rejected");
Check(!battle.MatchesActiveLayout(0x12345678, 0, battleFilter), "Active layout with the wrong path is rejected");

Check(battle.ConflictsWithPrefetch(solutionNinePathHash, 0, 276487), "Only the stale filter for the request path and territory conflicts");
Check(!battle.ConflictsWithPrefetch(solutionNinePathHash, 0, battleFilter), "Matching prefetched filter remains eligible");
Check(!battle.ConflictsWithPrefetch(solutionNinePathHash, 1186, 276487), "Another territory's prefetch is left to native selection");
Check(!battle.ConflictsWithPrefetch(0x12345678, 0, 276487), "Another path's prefetch is left to native selection");

int attempts = 0;
Check(seam.Invoke(cast, () =>
{
    Check(!seam.TryResolve(battle, out var fallback, requested => { attempts++; return !requested.ConflictsWithPrefetch(solutionNinePathHash, 0, 276487); }) &&
        fallback == battle, "Unsafe prefetch ownership leaves handling to the native routine");
    Check(!seam.TryResolve(battle, out var retry, _ => { attempts++; return true; }) && retry == battle,
        "Rejected override is not retried by a second callback");
}) == null && attempts == 1, "Rejected prefetch preparation cannot claim a delivered override");

Check(seam.Invoke(cast, () =>
{
    Check(seam.TryResolve(battle, out var prepared, requested => !requested.ConflictsWithPrefetch(solutionNinePathHash, 0, battleFilter)) &&
        prepared == battle, "A prepared prefetch allows the requested native scene arguments");
}) == battle, "Prepared scene request records the delivered arguments");

var saved = battle with { Filter = native.Filter };
var restore = new SceneCreationOverride.Options(null, saved.Filter, saved.Path, native.Territory);
Check(seam.Invoke(restore, () =>
{
    Check(restore.LoadFilter == saved.Filter, "Restoring a keyed origin sends the original key to LoadZone");
    Check(seam.TryResolve(saved, out var returned) && returned == saved, "Restore reaches the original filter rather than the default");
}) == saved, "Keyed restore records the same background and filter as the initial layout");

var observation = new SceneCreationOverride.ActiveScene(1186, battleFilter, solutionNinePathHash, 0, battleFilter, 41);
var confirmation = new SceneCreationOverride.Confirmation(1186, battle, 200);
Check(confirmation.Observe(default, 101) == null &&
    confirmation.Observe(observation with { Filter = native.Filter }, 102) == null,
    "A missing layout or uncommitted game filter cannot confirm a requested stage");
Check(confirmation.Observe(observation, 103) == null &&
    confirmation.Observe(observation with { Layout = 51 }, 104) == null,
    "A single matched frame or a replaced layout still waits for confirmation");
Check(confirmation.Observe(observation with { Layout = 51 }, 105) == true,
    "Committed game filter and the same matching active layout must persist across two samples");
var interrupted = new SceneCreationOverride.Confirmation(1186, battle, 200);
Check(interrupted.Observe(observation, 103) == null &&
    interrupted.Observe(observation with { LayoutFilter = native.Filter }, 104) == null &&
    interrupted.Observe(observation, 105) == null,
    "A mismatched native frame clears the previous confirmation sample");
var neverDelivered = new SceneCreationOverride.Confirmation(1186, null, 200);
Check(neverDelivered.Observe(observation, 101) == null && neverDelivered.Observe(observation, 200) == false,
    "An unrelated matching scene cannot confirm an undelivered callback");
var expired = new SceneCreationOverride.Confirmation(1186, battle, 200);
Check(expired.Observe(observation, 199) == null && expired.Observe(observation, 200) == false,
    "Deadline expiry rejects a pending stage before reporting success");

var battleTerritory = plain with { Territory = 1213 };
var naturalBattle = new SceneCreationOverride.Options(null, null, plain.Path, 1213, battleFilter);
Check(naturalBattle.Observe && !naturalBattle.Requested && naturalBattle.LoadFilter == 0,
    "The battle TerritoryType uses its native filter selection");
Check(seam.Invoke(naturalBattle, () =>
{
    Check(!seam.TryResolve(plain, out _), "An unrelated city reload cannot satisfy the battle request");
    Check(!seam.TryResolve(battle, out _), "An explicit battle key with raw territory zero cannot satisfy native battle loading");
    Check(seam.TryResolve(battleTerritory, out var observed) && observed == battleTerritory,
        "The same battle background and raw 1213/0 arguments reach CreateScene Original");
}) == battleTerritory, "Natural battle dispatch records its unchanged native arguments");

var battleLayout = new SceneCreationOverride.ActiveScene(1213, 0, solutionNinePathHash, 1213, 0, 62, battleFilter);
var naturalConfirmation = new SceneCreationOverride.Confirmation(1213, battleTerritory, 200, battleFilter);
Check(naturalConfirmation.Observe(battleLayout with { EffectiveFilter = 276487 }, 101) == null &&
    naturalConfirmation.Observe(battleLayout with { EffectiveFilter = null }, 102) == null &&
    naturalConfirmation.Observe(battleLayout, 103) == null &&
    naturalConfirmation.Observe(battleLayout, 104) == true,
    "The active battle layout must report the authored battle layer filter across two observations");

var dispatchedFilters = new List<uint>();
var rejectedPreparation = seam.InvokeNatural(cast, native.Filter, () => false, filter =>
{
    dispatchedFilters.Add(filter);
    Check(!seam.TryResolve(native, out _), "A failed pre-load release leaves no scoped scene arguments");
    return 42;
});
Check(!rejectedPreparation.Prepared && rejectedPreparation.Result == 42 && rejectedPreparation.Delivered == null &&
    dispatchedFilters.SequenceEqual(new[] { native.Filter }),
    "A failed pre-load release dispatches just once with the original filter");

bool prefetchReleased = false;
dispatchedFilters.Clear();
var switchDispatch = seam.InvokeNatural(cast, native.Filter, () => prefetchReleased = true, filter =>
{
    dispatchedFilters.Add(filter);
    Check(prefetchReleased && seam.TryResolve(battle, out _),
        "The alternate filter reaches the native loader after preparation");
    return 43;
});
Check(switchDispatch.Prepared && switchDispatch.Result == 43 && switchDispatch.Delivered == battle &&
    dispatchedFilters.SequenceEqual(new[] { battleFilter }), "A successful prepared switch dispatches the requested filter once");

dispatchedFilters.Clear();
var restoreDispatch = seam.InvokeNatural(default, native.Filter, () => true, filter =>
{
    dispatchedFilters.Add(filter);
    return 44;
});
Check(restoreDispatch.Prepared && restoreDispatch.Result == 44 && restoreDispatch.Delivered == null &&
    dispatchedFilters.SequenceEqual(new[] { native.Filter }), "Native restore preserves the game's original raw filter");

var pathPhase = SceneCreationOverride.VerifiedPathPhase("e3e4", alternate: true)!.Value;
var pathOptions = new SceneCreationOverride.Options(pathPhase.Background, pathPhase.Filter, plain.Path, plain.Territory,
    pathPhase.Filter);
Check(SceneCreationOverride.IsVerifiedPathPhase(stage, 133506) && SceneCreationOverride.IsVerifiedPathPhase(stage, 133507) &&
    !SceneCreationOverride.IsVerifiedPathPhase("ex4/copy/" + "e3e4", 133507) &&
    !SceneCreationOverride.IsVerifiedPathPhase(stage, 265277), "Path filter approval binds exact installed backgrounds to their own keys");
Check(pathOptions.LoadFilter == 133507, "Selecting a path-only phase supplies the explicit native filter");
var donorWithKey = plain with { Territory = 0, Filter = pathPhase.Filter };
var mappedPathPhase = donorWithKey with { Path = stage };
Check(seam.Invoke(pathOptions, () =>
{
    Check(!seam.TryResolve(plain, out _), "An unkeyed donor callback cannot claim the explicit path phase");
    Check(seam.TryResolve(donorWithKey, out var mapped) && mapped == mappedPathPhase,
        "An explicit path phase replaces the donor background while retaining the native raw selector");
}) == mappedPathPhase, "The confirmed path phase combines the alternate real background and authored filter");

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}
