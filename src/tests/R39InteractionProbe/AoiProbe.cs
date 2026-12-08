using System;
using System.Linq;
using TimelineRecorder.Mirror.V3;

internal static class AoiProbe
{
    internal static void Verify()
    {
        var grid = new AoiGrid();
        var center = Guid.NewGuid();
        var near = Guid.NewGuid();
        var far = Guid.NewGuid();
        grid.Update(center, 0, 0);
        grid.Update(near, 99, 0);
        grid.Update(far, 5000, 0);
        Check(grid.InterestOf(center).SequenceEqual(new[] { near }), "entry at 99 triggers the 100-unit spawn radius");
        Check(grid.InterestOf(far).Count == 0, "5km away stays out of range");

        grid.Update(near, 110, 0);
        Check(grid.InterestOf(center).Contains(near), "110 units keeps the unit (hysteresis keeps until 125)");
        Check(grid.TierFor(center, near) == AoiTier.Far, "110 units is the far tier");

        grid.Update(near, 40, 0);
        Check(grid.TierFor(center, near) == AoiTier.Near, "40 units is the near tier");
        grid.Update(near, 60, 0);
        Check(grid.TierFor(center, near) == AoiTier.Mid, "60 units is the mid tier");

        grid.Update(near, 126, 0);
        Check(!grid.InterestOf(center).Contains(near), "126 units releases the native unit");
        grid.Update(near, 50, 0);
        Check(grid.InterestOf(center).Contains(near), "re-entering restores the full subscription");
        grid.Remove(near);
        Check(!grid.InterestOf(center).Contains(near) && grid.Count == 2, "leaving the room clears the index");

        var crowd = new AoiGrid();
        var members = Enumerable.Range(0, 240).Select(_ => Guid.NewGuid()).ToArray();
        for (int index = 0; index < members.Length; index++)
            crowd.Update(members[index], index % 20, index / 20);
        int total = members.Sum(member => crowd.InterestOf(member).Count);
        Check(crowd.Count == 240 && members.All(member => crowd.InterestOf(member).Count == 239),
            $"240 members in one cluster see all 239 others (pairs={total / 2})");

        Check(AoiPolicy.EnterRadius == 100 && AoiPolicy.LeaveRadius == 125, "AOI radii are 100/125");
        Check(AoiPolicy.RateFor(AoiTier.Near) == 30 && AoiPolicy.RateFor(AoiTier.Mid) == 10 &&
            AoiPolicy.RateFor(AoiTier.Far) == 4, "tier rates are 30/10/4 Hz");
        Console.WriteLine($"PASS AOI grid: enter=100 leave=125 tiers 30/10/4Hz, 240-member cluster pairs={total / 2}");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
