using RQ.Domain;

namespace RQ.Planning;

/// <summary>One effective price level and how many slots list at it.</summary>
public readonly record struct PriceTerrace(int Price, int Slots);

/// <summary>
/// The vertical figures a spec resolves to at one Floor and Surface: the effective terrace count (after the Surface
/// clamp, before Rounding merges), the Rise between adjacent terraces in gil, and the Ceiling in gil.
/// </summary>
public readonly record struct TerraceResolution(int Terraces, decimal RiseGil, int Ceiling, bool ExactCeiling)
{
    public bool IsFlat => Terraces <= 1;
    public static TerraceResolution Flat(int floor) => new(1, 0, floor, false);
}

/// <summary>Which of a spec's three vertical fields is derived from the other two.</summary>
public enum TerraceField { Terraces, Rise, Ceiling }

/// <summary>One retainer's planned slots of an item on one character, in layout order.</summary>
public sealed record TerraceRetainerSurface(ulong RetainerId, int Slots);

/// <summary>One character's Surface of an item: its retainers in layout order.</summary>
public sealed record TerraceCharacterSurface(IReadOnlyList<TerraceRetainerSurface> Retainers)
{
    public int Slots => Retainers.Sum(r => Math.Max(0, r.Slots));
}

/// <summary>
/// Turns a typed Floor and a <see cref="PriceTerraceSpec"/> into concrete per-slot unit prices. Pure and deterministic:
/// the same inputs always produce the same prices, and every input slot receives exactly one price.
/// </summary>
public static class PriceTerracePlanner
{
    public const int MaxUnitPrice = 999_999_999;

    /// <summary>The auto (derived) field of a spec: its null field once two hold values; null when fewer than two hold.</summary>
    public static TerraceField? AutoField(PriceTerraceSpec? spec) => spec is null || spec.HeldCount < 2 ? null :
        spec.RiseValue is null ? TerraceField.Rise : spec.CeilingValue is null ? TerraceField.Ceiling :
        spec.Terraces is null ? TerraceField.Terraces : TerraceField.Rise;

    /// <summary>Nearest multiple of <paramref name="step"/> (midpoint away from zero), bounded to a listable price.</summary>
    public static int Snap(decimal value, int step)
    {
        var snapped = step <= 1
            ? Math.Round(value, MidpointRounding.AwayFromZero)
            : Math.Round(value / step, MidpointRounding.AwayFromZero) * step;
        return (int)Math.Clamp(snapped, 1, MaxUnitPrice);
    }

    /// <summary>Rise in gil at <paramref name="floor"/>, or null when the spec holds no Rise.</summary>
    public static decimal? RiseGil(int floor, PriceTerraceSpec spec) => spec.RiseValue is not { } rise ? null :
        spec.RiseUnit == TerraceValueUnit.Percent ? floor * (rise / 100m) : rise;

    /// <summary>Ceiling in gil at <paramref name="floor"/>: exact when typed in gil, else snapped to Rounding.</summary>
    public static int? CeilingGil(int floor, PriceTerraceSpec spec) => spec.CeilingValue is not { } ceiling ? null :
        spec.CeilingUnit == TerraceValueUnit.Gil ? (int)Math.Clamp(Math.Round(ceiling, MidpointRounding.AwayFromZero), 1, MaxUnitPrice)
            : Snap(floor * (1m + (ceiling / 100m)), spec.RoundingGil);

    /// <summary>
    /// Solves the 2-of-3 constraint <c>C = F + (N - 1) * R</c> at <paramref name="floor"/>, clamping the terrace count to
    /// <paramref name="surface"/>. Anything that cannot climb (fewer than two held fields, one slot, no Rise, a Ceiling at
    /// or under the Floor) degenerates silently to one Flat terrace.
    /// </summary>
    public static TerraceResolution Resolve(int floor, PriceTerraceSpec? spec, int surface)
    {
        floor = Math.Clamp(floor, 1, MaxUnitPrice);
        if (spec is null || surface <= 1 || AutoField(spec) is not { } auto || spec.Terraces is <= 1 && auto != TerraceField.Terraces)
            return TerraceResolution.Flat(floor);
        var limit = Math.Min(surface, PriceTerraceSpec.MaxTerraces);
        int n;
        int ceiling;
        var exact = false;
        switch (auto)
        {
            case TerraceField.Ceiling:
            {
                n = Math.Clamp(spec.Terraces!.Value, 1, limit);
                var rise = RiseGil(floor, spec)!.Value;
                if (n <= 1 || rise <= 0) return TerraceResolution.Flat(floor);
                ceiling = Snap(floor + ((n - 1) * rise), spec.RoundingGil);
                break;
            }
            case TerraceField.Rise:
                n = Math.Clamp(spec.Terraces!.Value, 1, limit);
                ceiling = CeilingGil(floor, spec)!.Value;
                exact = spec.CeilingUnit == TerraceValueUnit.Gil;
                break;
            default:
            {
                var rise = RiseGil(floor, spec)!.Value;
                ceiling = CeilingGil(floor, spec)!.Value;
                exact = spec.CeilingUnit == TerraceValueUnit.Gil;
                if (rise <= 0 || ceiling <= floor) return TerraceResolution.Flat(floor);
                n = (int)Math.Clamp(Math.Floor((ceiling - floor) / rise) + 1, 1, limit);
                break;
            }
        }
        if (n <= 1 || ceiling <= floor) return TerraceResolution.Flat(floor);
        return new(n, (ceiling - floor) / (decimal)(n - 1), ceiling, exact);
    }

    /// <summary>The Shape curve read at <paramref name="n"/> evenly spaced points (linear interpolation); empty is even.</summary>
    public static decimal[] Resample(IReadOnlyList<decimal>? shape, int n)
    {
        if (n <= 0) return [];
        if (shape is null || shape.Count == 0) return Enumerable.Repeat(1m, n).ToArray();
        if (shape.Count == n) return shape.ToArray();
        if (n == 1) return [1m];
        if (shape.Count == 1) return Enumerable.Repeat(shape[0], n).ToArray();
        var result = new decimal[n];
        for (var i = 0; i < n; i++)
        {
            var x = (decimal)i / (n - 1) * (shape.Count - 1);
            var a = (int)Math.Floor(x);
            var b = Math.Min(shape.Count - 1, a + 1);
            result[i] = shape[a] + ((shape[b] - shape[a]) * (x - a));
        }
        return result;
    }

    /// <summary>
    /// Splits <paramref name="surface"/> slots over <paramref name="n"/> terraces by the Shape's weights (largest remainder,
    /// ties toward lower terraces). Every terrace keeps at least one slot: when one would get none, one slot per terrace
    /// is reserved first and the rest apportioned by the same weights. The counts always sum to the Surface.
    /// </summary>
    public static int[] Allocate(int surface, int n, IReadOnlyList<decimal>? shape)
    {
        surface = Math.Max(0, surface);
        if (n <= 1 || surface <= 1) return [surface];
        n = Math.Min(n, surface);
        var weights = Resample(shape, n).Select(w => Math.Max(0m, w)).ToArray();
        if (weights.Sum() <= 0) weights = Enumerable.Repeat(1m, n).ToArray();
        var counts = Hamilton(surface, weights);
        if (counts.Any(c => c == 0))
            counts = Hamilton(surface - n, weights).Select(c => c + 1).ToArray();
        return counts;
    }

    private static int[] Hamilton(int total, decimal[] weights)
    {
        var sum = weights.Sum();
        var exact = weights.Select(w => total * w / sum).ToArray();
        var counts = exact.Select(e => (int)Math.Floor(e)).ToArray();
        var remainder = total - counts.Sum();
        foreach (var index in exact.Select((e, i) => (Fraction: e - counts[i], Index: i))
                     .OrderByDescending(x => x.Fraction).ThenBy(x => x.Index).Take(remainder).Select(x => x.Index))
            counts[index]++;
        return counts;
    }

    /// <summary>
    /// The prices of <paramref name="n"/> terraces for staggered character <paramref name="character"/> of
    /// <paramref name="characters"/>. The plan's <c>N × m</c> levels run evenly from Floor to Ceiling; character k's own
    /// span starts k levels up and climbs m levels per terrace, so the lead character starts on the Floor and the last one
    /// tops out on the Ceiling. A character with fewer terraces spaces them evenly over its own span. The lead's first
    /// price is the exact Floor and an exact-gil Ceiling is never rounded; everything else snaps to Rounding, stays within
    /// [Floor, Ceiling] and never descends.
    /// </summary>
    public static int[] LevelPrices(int floor, TerraceResolution resolution, int n, int rounding, int character = 0, int characters = 1)
    {
        floor = Math.Clamp(floor, 1, MaxUnitPrice);
        n = Math.Max(1, n);
        if (resolution.IsFlat) return Enumerable.Repeat(floor, n).ToArray();
        characters = Math.Max(1, characters);
        character = Math.Clamp(character, 0, characters - 1);
        var levels = (resolution.Terraces * characters) - 1;
        var delta = (resolution.Ceiling - floor) / (decimal)levels;
        var low = floor + (character * delta);
        var high = low + ((resolution.Terraces - 1) * characters * delta);
        var prices = new int[n];
        var previous = floor;
        for (var i = 0; i < n; i++)
        {
            var raw = n == 1 ? low : low + ((high - low) * i / (n - 1));
            var price = i == 0 && character == 0 ? floor
                : i == n - 1 && n > 1 && character == characters - 1 && resolution.ExactCeiling ? resolution.Ceiling
                : Snap(raw, rounding);
            price = Math.Max(previous, Math.Clamp(price, floor, resolution.Ceiling));
            prices[i] = price;
            previous = price;
        }
        return prices;
    }

    /// <summary>
    /// One character's effective staircase over <paramref name="surface"/> slots: terraces clamped to the Surface, slots
    /// apportioned by Shape, and adjacent terraces that Rounding lands on the same price merged into one.
    /// </summary>
    public static IReadOnlyList<PriceTerrace> Staircase(int floor, PriceTerraceSpec? spec, int surface, TerraceResolution resolution,
        int character = 0, int characters = 1)
    {
        if (surface <= 0) return [];
        var n = resolution.IsFlat ? 1 : Math.Min(resolution.Terraces, surface);
        var counts = Allocate(surface, n, spec?.Shape);
        var prices = LevelPrices(floor, resolution, counts.Length, spec?.RoundingGil ?? 1, character, characters);
        var merged = new List<PriceTerrace>();
        for (var i = 0; i < counts.Length; i++)
        {
            if (merged.Count > 0 && merged[^1].Price == prices[i]) merged[^1] = merged[^1] with { Slots = merged[^1].Slots + counts[i] };
            else merged.Add(new(prices[i], counts[i]));
        }
        return merged;
    }

    /// <summary>
    /// Concrete unit prices for every planned slot of one item: per character (lead first), per retainer (layout order),
    /// one ascending price per slot, exactly as many as that retainer's Slots. Characters without slots take no part in the
    /// stagger. Sequential lays each character's staircase across its retainers in order; Mirrored solves each retainer as
    /// its own Surface with the same Floor, Ceiling and Shape.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<int[]>> Materialize(int floor, PriceTerraceSpec? spec, IReadOnlyList<TerraceCharacterSurface> characters)
    {
        floor = Math.Clamp(floor, 1, MaxUnitPrice);
        var active = characters.Where(c => c.Slots > 0).ToList();
        var largest = active.Count == 0 ? 0 : active.Max(c => c.Slots);
        var resolution = Resolve(floor, spec, largest);
        var result = new List<IReadOnlyList<int[]>>();
        foreach (var character in characters)
        {
            var index = active.IndexOf(character);
            var retainers = character.Retainers.Select(r => new int[Math.Max(0, r.Slots)]).ToArray();
            if (index >= 0)
            {
                var spread = character.Retainers.Count(r => r.Slots > 0) > 1;
                if (spread && spec?.Layout == TerraceLayout.Mirrored)
                {
                    for (var r = 0; r < retainers.Length; r++)
                        Fill(retainers[r], Staircase(floor, spec, retainers[r].Length, resolution, index, active.Count));
                }
                else
                {
                    var sequence = Expand(Staircase(floor, spec, character.Slots, resolution, index, active.Count));
                    var cursor = 0;
                    foreach (var slots in retainers)
                        for (var s = 0; s < slots.Length; s++)
                            slots[s] = sequence[cursor++];
                }
            }
            result.Add(retainers);
        }
        return result;
    }

    /// <summary>The staircase as one ascending price per slot.</summary>
    public static int[] Expand(IReadOnlyList<PriceTerrace> terraces) => terraces.SelectMany(t => Enumerable.Repeat(t.Price, t.Slots)).ToArray();

    private static void Fill(int[] slots, IReadOnlyList<PriceTerrace> terraces)
    {
        var sequence = Expand(terraces);
        Array.Copy(sequence, slots, slots.Length);
    }

    /// <summary>The terrace a planned price belongs to among a character's distinct prices: 1-based, lowest first.</summary>
    public static int TerraceIndex(IReadOnlyList<int> distinctAscending, int price)
    {
        var index = 0;
        while (index < distinctAscending.Count && distinctAscending[index] < price) index++;
        return index + 1;
    }

    /// <summary>One-click starting shapes for the curve (sets the handles; not a mode).</summary>
    public static List<decimal> Preset(string name, int n)
    {
        n = Math.Max(1, n);
        var values = new List<decimal>(n);
        for (var i = 0; i < n; i++)
        {
            var t = n == 1 ? 0d : (double)i / (n - 1);
            var v = name switch
            {
                "Front" => 1 - (0.8 * t),
                "Back" => 0.2 + (0.8 * t),
                "Bell" => 0.2 + (0.8 * Math.Sin(Math.PI * t)),
                _ => 0.6,
            };
            values.Add(Math.Round((decimal)v, 2));
        }
        return values;
    }
}
