using RQ.Domain;
using RQ.Persistence;
using RQ.Planning;
using RQ.Runtime;
using RQ.UI;

namespace RQ.Tests;

// Materialization rewrites a terraced item's slots through the draft's slot regrouping. A slot lost or gained there
// would silently mis-list stock on the next market run, and it only shows as a wrong listing count in game.
public sealed class PriceTerraceConservationTests
{
    private static readonly OwnerScope Owner = new() { LocalContentId = 100, HomeWorldId = 93, CharacterName = "Lead", HomeWorldName = "World" };
    private static readonly OwnerScope Twin = new() { LocalContentId = 200, HomeWorldId = 94, CharacterName = "Twin", HomeWorldName = "Other" };

    [Fact]
    public void MaterializingATerraceSpecKeepsEveryRetainersSlotsAndUnits()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rq-terrace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var repository = new StateRepository(new QuartermasterStateStore(Path.Combine(directory, "state.json")));
            var session = new ListingPlanDraftSession(repository, (_, _) => 999, _ => false);
            session.Ensure(new QuartermasterRuntimeSnapshot(repository.Snapshot().Revision, 0, 0, 0, 0, DateTime.UtcNow, Owner, null!,
                new Dictionary<ulong, CachedRetainer>(), repository.Snapshot(), new BrowserProjection { Owner = Owner, Scopes = [], Items = [], Listings = [] },
                null!, null!, []));
            void Slots(ulong retainer, OwnerScope? character, params (uint Item, int Count, int Units)[] groups)
            {
                var plans = groups.SelectMany(g => Enumerable.Repeat(new ListingSlotPlan(g.Item, $"Item {g.Item}", ItemQualityPolicy.NqOnly, g.Units, 100_000, true), g.Count))
                    .Select((plan, i) => (ListingSlotKey.Free(i), (ListingSlotPlan?)plan)).ToArray();
                Assert.NotNull(session.RewriteSlots(retainer, $"Retainer {retainer}", plans, character));
            }
            // Lead: 11 + 5 slots of the item (one a 2-unit stack) beside another item; Twin: 3 slots, fewer than most specs' terraces.
            Slots(10, null, (1, 10, 1), (1, 1, 2), (2, 2, 1));
            Slots(11, null, (1, 5, 1));
            Slots(20, Twin, (1, 3, 1));
            (int Slots, int Units) Totals(ulong retainer) => (
                session.Draft!.Assignments.Where(a => a.RetainerId == retainer).Sum(a => a.ListingCount),
                session.Draft!.Assignments.Where(a => a.RetainerId == retainer).Sum(a => a.ListingCount * a.QuantityPerListing));
            var before = new[] { 10ul, 11ul, 20ul }.ToDictionary(r => r, Totals);

            PriceTerraceSpec[] specs =
            [
                // Staggered Sequential climb across both characters.
                new() { Terraces = 4, RiseValue = 5, RiseUnit = TerraceValueUnit.Percent, RoundingGil = 1_000 },
                // Mirrored, with an exact gil Ceiling and a lopsided Shape.
                new() { Terraces = 5, CeilingValue = 920_000, CeilingUnit = TerraceValueUnit.Gil, Layout = TerraceLayout.Mirrored, Shape = [1m, 0m, .2m, .9m] },
                // Coarse Rounding over a narrow span merges adjacent terraces.
                new() { Terraces = 10, CeilingValue = 3, CeilingUnit = TerraceValueUnit.Percent, RoundingGil = 10_000 },
                // More terraces than any retainer or the Twin has slots, Mirrored.
                new() { Terraces = 30, RiseValue = 1, RiseUnit = TerraceValueUnit.Percent, RoundingGil = 100, Layout = TerraceLayout.Mirrored },
            ];
            var floor = 800_000;
            foreach (var spec in specs)
            {
                session.SetItemTerraceOverride(1, ItemQualityPolicy.NqOnly, spec);
                floor -= 10_000;
                Assert.True(session.SetItemFloorWithTerrace(1, ItemQualityPolicy.NqOnly, floor) > 0);
                Assert.True(session.Draft!.Assignments.Where(a => a.ItemId == 1).Select(a => a.UnitPrice).Distinct().Count() > 1);
                foreach (var (retainer, totals) in before)
                    Assert.Equal(totals, Totals(retainer));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }
}
