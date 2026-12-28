namespace AwaConnect.Lab;

// Offline occupancy model. The only inputs are frequency tables from
// disposable gateways. An outcome is an intersection, never an app session.
internal static class MappingReplay
{
    private const int Replays = 8192;
    private const int Seed = 20261228;

    private readonly record struct Bin(int Left, int Right, int Count);
    private readonly record struct Profile(int Width, bool Both, string Medium, int Retries);

    internal static void Run(Options options)
    {
        int expected = options.Int("--expected", 0);
        options.End();
        Check(expected is >= 1 and <= 256, "Specify the number of independent fixtures");
        Profile? profile = null;
        var seen = new HashSet<int>();
        int awa = 0, limited = 0, complete = 0, rights = 0;
        var probabilities = new (double Full, double Limited)[expected];
        while (Console.ReadLine() is { } line)
        {
            var row = Parse(line);
            var observation = row["observations"];
            int retries = row["limit"]?.GetValue<int>() ?? row["retries"]?.GetValue<int>() ?? -1;
            if (retries == -1) retries = 2;
            var p = observation == null
                ? new Profile(row.I("width"), row.B("both"), row.S("medium"), retries)
                : new Profile(row.I("sharing"), row.B("both"), row.Opt("provider") switch
                    { null => "center", "auto" => "file", "helper" => "helper", _ => "" }, retries);
            profile ??= p;
            Check(p == profile && p.Width is 1024 or 2048 or 4096 or 16384 &&
                p.Medium is "center" or "helper" or "file" && p.Retries is 0 or 2,
                "Use one network profile and retry policy at a time");
            int trial = observation == null ? row.I("trial") : seen.Count + 1;
            int left = observation?.I("aEdges") ?? row.I("left");
            int right = observation?.I("bEdges") ?? row.I("right");
            Check(trial >= 1 && trial <= expected && seen.Add(trial), "Missing or duplicate fixture");
            // Several rounds can now produce more distinct pairs than
            // there are labels in either gateway's allocation pool.
            Check(left is > 0 and < ObservationLimit && right is > 0 and < ObservationLimit);
            rights += right;
            var shape = (observation ?? row).At("shape");
            var groups = shape.A(p.Both ? "variablePeer" : "fixedPeer").Select(Bucket).ToArray();
            Check(groups.Length is > 0 and <= 1024 &&
                groups.Sum(x => x.Count) <= p.Width &&
                groups.All(x => x.Left <= p.Width && x.Right <= p.Width) &&
                groups.Sum(x => (long)x.Left * x.Count) == left &&
                groups.Sum(x => (long)x.Right * x.Count) <= right);
            var quantities = p.Both ? Classes(shape, right) : [];
            Check(quantities.Length <= p.Width && quantities.All(x => x <= p.Width));
            // Two independent streams; changing input order cannot alter a fixture.
            int offset = trial * 101 + p.Width * 17 + (p.Both ? 7 : 0) +
                (p.Medium switch { "center" => 0, "helper" => 2, _ => 4 });
            var actual = new Random(Seed + offset);
            var reference = new Random(Seed + offset + 1);
            // The historical one-sided comparator uses a single set.
            // It saturates at the width even if the measured cost exceeds it.
            int comparable = Math.Min(right, p.Width);
            probabilities[trial - 1] = Coverage(groups, p.Width, p.Both, comparable);
            var sampled = DrawCoverage(reference, p.Width, p.Both, groups, comparable);
            complete += sampled.Full;
            limited += sampled.Limited;
            awa += p.Both ? Resample(actual, p.Width, groups, quantities)
                : Stable(actual, p.Width, groups);
        }
        Check(seen.Count == expected && profile != null, "Incomplete fixture set");
        // Keep floating-point reductions deterministic when fixtures arrive out of order.
        double fullExpectation = 0, limitedExpectation = 0;
        foreach (var item in probabilities)
        {
            fullExpectation += item.Full;
            limitedExpectation += item.Limited;
        }
        int draws = Replays * expected;
        Check(limited <= complete && Math.Abs(complete - fullExpectation * Replays) < 4 * Math.Sqrt(draws) &&
            Math.Abs(limited - limitedExpectation * Replays) < 4 * Math.Sqrt(draws));
        var key = profile.Value;
        Console.WriteLine(Fields(new
        {
            medium = key.Medium, width = key.Width, both = key.Both, retries = key.Retries, fixtures = expected, draws,
            seed = Seed, awa, limited, complete, meanRight = (double)rights / expected,
            idealProbability = fullExpectation / expected, equalProbability = limitedExpectation / expected
        }).ToJsonString());
    }

    private static Bin Bucket(JsonNode values)
    {
        Check(values is JsonArray { Count: 3 });
        var b = new Bin(values[0]!.GetValue<int>(), values[1]!.GetValue<int>(), values[2]!.GetValue<int>());
        Check(b.Left is > 0 and < ObservationLimit && b.Right is >= 0 and < ObservationLimit && b.Count is > 0 and < ObservationLimit);
        return b;
    }

    private static int[] Classes(JsonNode shape, int total)
    {
        List<int> result = [];
        foreach (var row in shape.A("rightClasses"))
        {
            Check(row is JsonArray { Count: 2 });
            int weight = row[0]!.GetValue<int>(), n = row[1]!.GetValue<int>();
            Check(weight > 0 && weight <= total && n > 0 && n <= total - result.Count);
            for (int i = 0; i < n; ++i) result.Add(weight);
        }
        Check(result.Sum() == total);
        return result.ToArray();
    }

    // Probability that two independent sets of the given sizes have no
    // common member. Only cardinalities are used; no actual labels exist.
    private static double Miss(int size, int a, int b)
    {
        if (a + b > size) return 0;
        if (a > b) (a, b) = (b, a);
        double miss = 1;
        for (int i = 0; i < a; ++i) miss *= 1 - (double)b / (size - i);
        return miss;
    }

    // Simulate drawing without replacement using counts only. The separate
    // exact check uses the hypergeometric probability in Miss.
    private static bool Intersects(Random random, int size, int a, int b)
    {
        if (a > b) (a, b) = (b, a);
        for (int i = 0; i < a; ++i)
            if (random.Next(size - i) < b) return true;
        return false;
    }

    private static int Stable(Random random, int width, Bin[] bins)
    {
        bool Match()
        {
            foreach (var b in bins)
                for (int j = 0; j < b.Count; ++j)
                    if (Intersects(random, width, b.Left, b.Right)) return true;
            return false;
        }
        int hits = 0;
        for (int i = 0; i < Replays; ++i)
            if (Match()) ++hits;
        return hits;
    }

    // Uniformly relabel one side of the observed histogram, then redraw
    // the opposite side within each anonymous class. Empty classes are implicit.
    private static int Resample(Random random, int width, Bin[] bins, int[] quantities)
    {
        var frequencies = bins.Select(b => b.Count).ToArray();
        var remaining = new int[bins.Length];
        int hits = 0;
        for (int i = 0; i < Replays; ++i)
        {
            frequencies.CopyTo(remaining, 0);
            int size = width;
            foreach (int weight in quantities)
            {
                int rank = random.Next(size--);
                int j = 0;
                while (j < remaining.Length && rank >= remaining[j]) rank -= remaining[j++];
                if (j == remaining.Length) continue;
                --remaining[j];
                if (!Intersects(random, width, bins[j].Left, weight)) continue;
                ++hits;
                break;
            }
        }
        return hits;
    }

    // Resample the compatibility of every nonempty anonymous class. Then
    // restrict the same draw to the measured number of distinct states.
    private static (int Full, int Limited) DrawCoverage(Random random, int width, bool both,
        Bin[] bins, int budget)
    {
        int full = 0, limited = 0;
        int[] stable = both ? [] : bins.Where(b => b.Right > 0)
            .SelectMany(b => Enumerable.Repeat(b.Left, b.Count)).ToArray();
        if (!both && stable.Length == 0) return (0, 0);
        for (int i = 0; i < Replays; ++i)
        {
            int compatible = 0;
            if (!both) compatible = stable[random.Next(stable.Length)];
            else
                foreach (var b in bins)
                    for (int j = 0; j < b.Count; ++j)
                        if (random.Next(width) < b.Left) ++compatible;
            if (compatible == 0) continue;
            ++full;
            if (Intersects(random, width, compatible, budget)) ++limited;
        }
        return (full, limited);
    }

    // Distribution of the number of compatible classes when just one
    // side has ideal coverage. Even complete coverage cannot force the
    // other equality when the gateway changes the mapping per counterpart.
    private static (double Full, double Limited) Coverage(Bin[] bins, int width, bool both, int budget)
    {
        if (!both)
        {
            int choices = 0;
            double mass = 0;
            foreach (var b in bins)
            {
                if (b.Right == 0) continue;
                choices += b.Count;
                mass += b.Count * (1 - Miss(width, b.Left, budget));
            }
            return choices == 0 ? (0, 0) : (1, mass / choices);
        }

        var probability = new double[1 + bins.Sum(b => b.Count)];
        probability[0] = 1;
        int count = 0;
        foreach (var b in bins)
        {
            double p = (double)b.Left / width;
            for (int n = 0; n < b.Count; ++n)
            {
                for (int k = ++count; k > 0; --k)
                    probability[k] += p * (probability[k - 1] - probability[k]);
                probability[0] *= 1 - p;
            }
        }
        Check(Math.Abs(probability.Sum() - 1) < 1e-10);
        double equal = 0;
        for (int k = 1; k < probability.Length && probability[k] != 0; ++k)
            equal += probability[k] * (1 - Miss(width, k, budget));
        return (1 - probability[0], equal);
    }
}
