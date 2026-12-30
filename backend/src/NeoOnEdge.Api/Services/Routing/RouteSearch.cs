namespace NeoOnEdge.Api.Services.Routing;

/// <summary>Holder whose state is swapped when a pool is re-read, so the graph itself does not need rebuilding.</summary>
public sealed class PoolSlot(LiquidityPool pool)
{
    private volatile LiquidityPool current = pool;
    public LiquidityPool Current { get => current; set => current = value; }
}

public readonly record struct RouteHop(PoolSlot Slot, bool AToB)
{
    public LiquidityPool Pool => Slot.Current;
    public ChainToken From => AToB ? Pool.TokenA : Pool.TokenB;
    public ChainToken To => AToB ? Pool.TokenB : Pool.TokenA;
}

public sealed record RoutePath(RouteHop[] Hops, long GrossOut)
{
    public string Key { get; } = string.Join('-', Hops.Select(hop => hop.Pool.Key));

    /// <summary>Uses only Alcor pools, so it can be sent straight to swap.alcor without the Neo fee.</summary>
    public bool IsAlcorOnly => Hops.All(hop => hop.Pool.Src == "a2");
    public bool IsExact => Hops.All(hop => hop.Pool.IsExact);

    public long Simulate(long amountIn)
    {
        foreach (var hop in Hops)
        {
            amountIn = hop.Pool.Quote(hop.AToB, amountIn);
            if (amountIn <= 0) return 0;
        }

        return amountIn;
    }
}

public sealed class PoolGraph
{
    private static readonly RouteHop[] None = [];
    private readonly Dictionary<string, RouteHop[]> edges;

    public IReadOnlyDictionary<string, PoolSlot> Slots { get; }
    public IReadOnlyDictionary<string, ChainToken> Tokens { get; }

    public PoolGraph(IReadOnlyDictionary<string, PoolSlot> slots)
    {
        Slots = slots;
        var tokens = new Dictionary<string, ChainToken>(StringComparer.Ordinal);
        var building = new Dictionary<string, List<RouteHop>>(StringComparer.Ordinal);
        foreach (var slot in slots.Values)
        {
            var pool = slot.Current;
            tokens.TryAdd(pool.TokenA.Id, pool.TokenA);
            tokens.TryAdd(pool.TokenB.Id, pool.TokenB);
            Add(pool.TokenA.Id, new RouteHop(slot, true));
            Add(pool.TokenB.Id, new RouteHop(slot, false));
        }

        Tokens = tokens;
        edges = building.ToDictionary(x => x.Key, x => x.Value.ToArray(), StringComparer.Ordinal);

        void Add(string token, RouteHop hop)
        {
            if (!building.TryGetValue(token, out var list)) building[token] = list = [];
            list.Add(hop);
        }
    }

    public IReadOnlyList<RouteHop> From(string tokenId) => edges.GetValueOrDefault(tokenId, None);
}

/// <summary>
/// Hop-by-hop search that carries the real trade amount. For every token it keeps the few largest amounts
/// reachable in N hops, so a pool is judged by what it pays out for this trade and not by its size.
/// </summary>
public static class RouteSearch
{
    private const int StatesPerToken = 3;

    private sealed record State(State? Previous, RouteHop Hop, long Amount, string Token, bool AlcorOnly, int Depth)
    {
        public bool Uses(PoolSlot slot)
        {
            for (var state = this; state?.Previous is not null; state = state.Previous)
                if (ReferenceEquals(state.Hop.Slot, slot)) return true;
            return false;
        }

        public bool Visits(string token)
        {
            for (var state = this; state is not null; state = state.Previous)
                if (state.Token == token) return true;
            return false;
        }
    }

    /// <param name="usable">Rejects pools (blocked pools, excluded tokens). Passing input == output finds cycles.</param>
    public static IReadOnlyList<RoutePath> Find(
        PoolGraph graph, string input, string output, long amount, int maxHops, int maxPaths,
        Func<LiquidityPool, bool> usable, CancellationToken ct = default)
    {
        var found = new List<State>();
        var distance = DistancesTo(graph, output, maxHops);
        var layer = new List<State> { new(null, default, amount, input, true, 0) };

        for (var depth = 1; depth <= maxHops && layer.Count > 0; depth++)
        {
            ct.ThrowIfCancellationRequested();
            var next = new Dictionary<(string Token, bool AlcorOnly), List<State>>();
            foreach (var state in layer)
            {
                foreach (var hop in graph.From(state.Token))
                {
                    var pool = hop.Pool;
                    var to = hop.AToB ? pool.TokenB.Id : pool.TokenA.Id;
                    var arrives = to == output;
                    if (!arrives && (!distance.TryGetValue(to, out var left) || left > maxHops - depth)) continue;
                    if (!arrives && state.Visits(to)) continue;
                    if (state.Uses(hop.Slot) || !usable(pool)) continue;

                    var received = pool.Quote(hop.AToB, state.Amount);
                    if (received <= 0) continue;

                    var alcorOnly = state.AlcorOnly && pool.Src == "a2";
                    if (arrives)
                    {
                        found.Add(new State(state, hop, received, to, alcorOnly, depth));
                        continue;
                    }

                    var key = (to, alcorOnly);
                    if (!next.TryGetValue(key, out var best)) next[key] = best = new List<State>(StatesPerToken + 1);
                    if (best.Count == StatesPerToken && best[^1].Amount >= received) continue;
                    var index = best.FindIndex(x => x.Amount < received);
                    best.Insert(index < 0 ? best.Count : index, new State(state, hop, received, to, alcorOnly, depth));
                    if (best.Count > StatesPerToken) best.RemoveAt(StatesPerToken);
                }
            }

            layer = next.Values.SelectMany(x => x).ToList();
        }

        // Keep both kinds: the best mixed routes and the Alcor-only reference.
        return found.Where(x => !x.AlcorOnly).OrderByDescending(x => x.Amount).Take(maxPaths)
            .Concat(found.Where(x => x.AlcorOnly).OrderByDescending(x => x.Amount).Take(maxPaths))
            .Select(ToPath)
            .OrderByDescending(x => x.GrossOut)
            .ToArray();
    }

    private static RoutePath ToPath(State state)
    {
        var hops = new RouteHop[state.Depth];
        for (var current = state; current.Previous is not null; current = current.Previous)
            hops[current.Depth - 1] = current.Hop;
        return new RoutePath(hops, state.Amount);
    }

    private static Dictionary<string, int> DistancesTo(PoolGraph graph, string output, int maxHops)
    {
        var distance = new Dictionary<string, int>(StringComparer.Ordinal) { [output] = 0 };
        var frontier = new List<string> { output };
        for (var step = 1; step < maxHops; step++)
        {
            var next = new List<string>();
            foreach (var token in frontier)
                foreach (var hop in graph.From(token))
                    if (distance.TryAdd(hop.To.Id, step)) next.Add(hop.To.Id);
            frontier = next;
        }

        return distance;
    }
}

public sealed record SplitLeg(RoutePath Path, long AmountIn, long GrossOut, long NetOut);

public static class RouteSplitter
{
    private const int Chunks = 40;
    private const int MaxLegs = 4;
    private const int Starts = 4;

    /// <summary>Best division of the input over routes that share no pool, or null when one route is just as good.</summary>
    public static IReadOnlyList<SplitLeg>? Split(IReadOnlyList<RoutePath> candidates, long amount, Func<RoutePath, long, long> net)
    {
        if (amount < Chunks * 10L || candidates.Count < 2) return null;

        var curves = candidates.Select(path =>
        {
            var curve = new long[Chunks + 1];
            for (var chunk = 1; chunk <= Chunks; chunk++)
                curve[chunk] = net(path, path.Simulate(Share(amount, chunk)));
            return curve;
        }).ToArray();
        var order = Enumerable.Range(0, candidates.Count).OrderByDescending(i => curves[i][Chunks]).ToArray();
        var pools = candidates.Select(path => path.Hops.Select(hop => hop.Pool.Key).ToHashSet(StringComparer.Ordinal)).ToArray();

        long bestTotal = curves[order[0]][Chunks];
        List<int>? bestLegs = null;
        int[]? bestShares = null;

        foreach (var start in order.Take(Starts))
        {
            var legs = new List<int> { start };
            var total = curves[start][Chunks];
            while (legs.Count < MaxLegs)
            {
                var addition = -1;
                int[]? shares = null;
                foreach (var candidate in order)
                {
                    if (legs.Any(leg => leg == candidate || pools[leg].Overlaps(pools[candidate]))) continue;
                    var (sum, division) = Allocate([.. legs, candidate], curves);
                    if (sum <= total) continue;
                    (total, addition, shares) = (sum, candidate, division);
                }

                if (addition < 0) break;
                legs.Add(addition);
                if (total <= bestTotal) continue;
                (bestTotal, bestLegs, bestShares) = (total, [.. legs], shares);
            }
        }

        if (bestLegs is null || bestShares is null) return null;

        var result = new List<SplitLeg>();
        long assigned = 0;
        var used = Enumerable.Range(0, bestLegs.Count).Where(i => bestShares[i] > 0).ToArray();
        foreach (var i in used)
        {
            var input = i == used[^1] ? amount - assigned : Share(amount, bestShares[i]);
            assigned += input;
            var path = candidates[bestLegs[i]];
            var gross = path.Simulate(input);
            result.Add(new SplitLeg(path, input, gross, net(path, gross)));
        }

        return result.Count > 1 ? result : null;
    }

    private static long Share(long amount, int chunks) => (long)((Int128)amount * chunks / Chunks);

    /// <summary>Gives each chunk to the route that pays most for it; optimal because output curves are concave.</summary>
    private static (long Total, int[] Shares) Allocate(int[] legs, long[][] curves)
    {
        var shares = new int[legs.Length];
        long total = 0;
        for (var chunk = 0; chunk < Chunks; chunk++)
        {
            var best = 0;
            var bestGain = long.MinValue;
            for (var i = 0; i < legs.Length; i++)
            {
                var curve = curves[legs[i]];
                var gain = curve[shares[i] + 1] - curve[shares[i]];
                if (gain > bestGain) (best, bestGain) = (i, gain);
            }

            shares[best]++;
            total += bestGain;
        }

        return (total, shares);
    }
}
