using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Options;
using NeoOnEdge.Core.Configuration;

namespace NeoOnEdge.Api.Services.Routing;

/// <summary>One transfer that executes (part of) a trade.</summary>
public sealed record PlannedLeg(RoutePath Path, string Contract, long AmountIn, long GrossOut, long NetOut);

/// <param name="Verified">True when a node executed the plan, false when no simulation was possible.</param>
public sealed record RoutePlan(IReadOnlyList<PlannedLeg> Legs, long NetOut, bool Verified);

public sealed record RouteComparison(
    ChainToken? Input, ChainToken? Output, RoutePlan? Alcor, RoutePlan? Neo, RoutePlan? Split, string? NeoReason, string? SplitReason);

public sealed class RouteEngine(
    ChainPoolSource source, RouteVerifier verifier, IOptions<AppSettings> settings, ILogger<RouteEngine> log)
{
    private const string AlcorContract = "swap.alcor";
    private const int SearchPaths = 24;
    private const int RefreshRounds = 6;
    private const int VerificationRounds = 5;
    // A quote is about to be signed, so it uses pools read moments ago. A scan covers far more pools and is simulated anyway.
    private static readonly TimeSpan QuoteFreshness = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ScanFreshness = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan VerificationBudget = TimeSpan.FromSeconds(6);
    private const int SeparateGroups = 4;
    private const long DustUnits = 1_000;
    private const int MaxMemoLength = 256;
    // Less than this below the pool maths is rounding or a trade landing in between; more means a transfer tax.
    private const decimal AcceptedShortfall = 0.005m;
    private const decimal MinimumSplitGain = 1.0005m;

    private readonly ConcurrentDictionary<string, DateTimeOffset> blocked = new(StringComparer.Ordinal);

    public int FeeBps => Math.Clamp(settings.Value.NeoRouteFeeBps, 0, 100);
    public int MaxHops => Math.Clamp(settings.Value.NeoRouteMaxHops, 1, 6);

    public Task WaitUntilReadyAsync(CancellationToken ct) => source.WaitUntilReadyAsync(ct);

    public ChainToken? FindToken(string id) => source.Graph.Tokens.GetValueOrDefault(id);

    public async Task<RouteComparison> CompareAsync(string inputId, string outputId, long amount, int maxHops, bool verify, CancellationToken ct)
    {
        await source.WaitUntilReadyAsync(ct);
        var input = source.Graph.Tokens.GetValueOrDefault(inputId);
        var output = source.Graph.Tokens.GetValueOrDefault(outputId);
        if (input is null || output is null || inputId == outputId)
        {
            var reason = input is null || output is null ? "No pool on a supported exchange holds this token." : "Choose two different tokens.";
            return new RouteComparison(input, output, null, null, null, reason, reason);
        }

        RoutePlan? alcor = null, neo = null, split = null;
        var watch = Stopwatch.StartNew();
        for (var round = 0; round < VerificationRounds; round++)
        {
            var paths = await FindPathsAsync(inputId, outputId, amount, maxHops, verify ? QuoteFreshness : ScanFreshness, ct);
            var candidates = paths.Where(path => Net(path, path.GrossOut) > 0).ToArray();
            var alcorPlans = Singles(candidates.Where(path => path.IsAlcorOnly).Take(verify ? 2 : 1));
            var neoPlans = Singles(candidates.Where(path => !path.IsAlcorOnly).Take(verify ? 3 : 1));
            var legs = RouteSplitter.Split(candidates, amount, Net);
            var splitPlan = legs is null
                ? null
                : new RoutePlan(legs.Select(leg => Leg(leg.Path, leg.AmountIn, leg.GrossOut)).ToArray(), legs.Sum(leg => leg.NetOut), false);
            if (!verify)
            {
                (alcor, neo, split) = (alcorPlans.FirstOrDefault(), neoPlans.FirstOrDefault(), splitPlan);
                break;
            }

            var checks = await Task.WhenAll(alcorPlans.Concat(neoPlans).Append(splitPlan).Select(CheckAsync));
            alcor = checks.Take(alcorPlans.Length).FirstOrDefault(check => check.Plan is not null).Plan;
            neo = checks.Skip(alcorPlans.Length).Take(neoPlans.Length).FirstOrDefault(check => check.Plan is not null).Plan;
            split = checks[^1].Plan;

            var missing = (alcor is null && alcorPlans.Length > 0) || (neo is null && neoPlans.Length > 0) || checks[^1].Rejected;
            if (!missing || watch.Elapsed > VerificationBudget) break;
        }

        if (split is not null && split.NetOut < Math.Max(alcor?.NetOut ?? 0, neo?.NetOut ?? 0) * MinimumSplitGain) split = null;
        return new RouteComparison(
            input, output, alcor, neo, split,
            neo is null ? "No executable route through Defibox, Taco or NeftyBlocks for this pair and size." : null,
            split is null ? "Splitting this trade does not beat the best single route." : null);

        RoutePlan[] Singles(IEnumerable<RoutePath> paths)
            => paths.Select(path => new RoutePlan([Leg(path, amount, path.GrossOut)], Net(path, path.GrossOut), false)).ToArray();

        async Task<(RoutePlan? Plan, bool Rejected)> CheckAsync(RoutePlan? plan)
        {
            if (plan is null) return (null, false);
            var result = await VerifyAsync(input, output, plan, 0, null, ct);
            if (result.Status == VerificationStatus.Unavailable) return (plan, false);
            if (result.Status == VerificationStatus.Confirmed)
                return (plan with { NetOut = Math.Min(plan.NetOut, result.Received), Verified = true }, false);
            await BlockAsync(plan, result.Reason, ct);
            return (null, true);
        }
    }

    /// <summary>Best profitable round trips input → … → input for one amount, before simulation.</summary>
    /// <param name="avoid">Pool keys the caller does not want, on top of the blocked ones.</param>
    public async Task<IReadOnlyList<RoutePlan>> FindCyclesAsync(
        string tokenId, long amount, int maxHops, IReadOnlySet<string> avoid, CancellationToken ct)
    {
        await source.WaitUntilReadyAsync(ct);
        var paths = await FindPathsAsync(tokenId, tokenId, amount, maxHops, ScanFreshness, ct, avoid);
        // An Alcor-only cycle would not go through swap.neo, whose minimum return is what makes a cycle safe.
        return paths.Select(path => Plan(path, amount, settings.Value.ContractAccount))
            .Where(plan => plan.NetOut > amount)
            .OrderByDescending(plan => plan.NetOut)
            .ToArray();
    }

    /// <summary>Same route at another size, using the current pool state.</summary>
    public RoutePlan Resize(RoutePlan plan, long amount) => Plan(plan.Legs[0].Path, amount, plan.Legs[0].Contract);

    /// <summary>Simulates a plan and treats a payout clearly below the pool maths as a rejection.</summary>
    public async Task<Verification> VerifyAsync(
        ChainToken input, ChainToken output, RoutePlan plan, long minimumReturn, string? payer, CancellationToken ct)
    {
        var trader = payer ?? settings.Value.RouteSimulationAccount;
        var legs = plan.Legs.Select(leg => (leg.Contract, leg.AmountIn, BuildMemo(leg, output, minimumReturn, trader))).ToArray();
        var result = await verifier.VerifyAsync(input, output, legs, payer, ct);
        return result.Status == VerificationStatus.Confirmed && result.Received < Math.Floor(plan.NetOut * (1 - AcceptedShortfall)) - 2
            ? new Verification(VerificationStatus.Rejected, result.Received, $"Paid {output.FormatAsset(result.Received)} instead of {output.FormatAsset(plan.NetOut)}.")
            : result;
    }

    /// <summary>Finds which pool made a plan fail and stops using it for a while; falls back to blocking the route.</summary>
    /// <returns>Every pool that failed, including those that only failed because the amount was dust.</returns>
    public async Task<IReadOnlyCollection<string>> BlockAsync(RoutePlan plan, string? reason, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow;
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var culprits = new HashSet<string>(StringComparer.Ordinal);
        foreach (var leg in plan.Legs)
        {
            var hops = leg.Path.Hops;
            var amounts = new long[hops.Length];
            for (var (i, amount) = (0, leg.AmountIn); i < hops.Length; i++)
            {
                amounts[i] = amount;
                amount = hops[i].Pool.Quote(hops[i].AToB, amount);
            }

            var bad = await Task.WhenAll(hops.Select(async (hop, i) =>
            {
                var path = new RoutePath([hop], hop.Pool.Quote(hop.AToB, amounts[i]));
                var check = await VerifyAsync(hop.From, hop.To, Plan(path, amounts[i], settings.Value.ContractAccount), 0, null, ct);
                if (check.Status == VerificationStatus.Rejected) lock (failed) failed.Add(hop.Pool.Key);
                // An error on a dust amount is rounding ("must transfer positive quantity") and says nothing about the pool.
                return check.Status == VerificationStatus.Rejected &&
                       (check.Received > 0 || (amounts[i] >= DustUnits && path.GrossOut >= DustUnits));
            }));

            for (var i = 0; i < hops.Length; i++)
            {
                if (!bad[i]) continue;
                // When both pools around a token fail, the token is the problem (a transfer tax, or frozen).
                if (i + 1 < hops.Length && bad[i + 1]) culprits.Add(hops[i].To.Id);
                else if (i == 0 || !bad[i - 1]) culprits.Add(hops[i].Pool.Key);
            }

        }

        foreach (var culprit in culprits) blocked[culprit] = until.AddHours(6);
        // One bad leg fails the whole transaction, so the other legs of a split are only suspects when no culprit was found.
        if (culprits.Count == 0)
            foreach (var leg in plan.Legs) blocked[leg.Path.Key] = until.AddMinutes(5);
        log.LogInformation("Route {Route} failed simulation ({Reason}); blocked {Blocked}",
            string.Join(" + ", plan.Legs.Select(leg => leg.Path.Key)), reason, culprits.Count > 0 ? string.Join(", ", culprits) : "this route only");

        return failed;
    }

    public bool IsBlocked(RoutePlan plan)
        => plan.Legs.Any(leg => IsBlocked(leg.Path.Key) || leg.Path.Hops.Any(hop => !IsUsable(hop.Pool)));

    public string BuildMemo(PlannedLeg leg, ChainToken output, long minimumReturn, string receiver)
        => leg.Contract == AlcorContract
            ? $"swapexactin#{string.Join(',', leg.Path.Hops.Select(hop => hop.Pool.PairId))}#{receiver}#{output.FormatAsset(minimumReturn)}@{output.Contract}#0"
            : $"swap,{minimumReturn},{output.Symbol}@{output.Contract}|{string.Join('-', leg.Path.Hops.Select(hop => $"{hop.Pool.PairId}@{hop.Pool.Src}"))}";

    /// <summary>
    /// Searches, re-reads the pools of the leading routes, and searches again until the leaders stop changing.
    /// </summary>
    private async Task<IReadOnlyList<RoutePath>> FindPathsAsync(string input, string output, long amount, int maxHops, TimeSpan maxAge, CancellationToken ct,
        IReadOnlySet<string>? avoid = null)
    {
        bool Usable(LiquidityPool pool) => IsUsable(pool) && avoid?.Contains(pool.Key) != true;

        IReadOnlyList<RoutePath> paths = [];
        maxHops = Math.Clamp(maxHops, 1, MaxHops);
        for (var round = 0; round < RefreshRounds; round++)
        {
            var graph = source.Graph;
            var separate = input == output || amount < 100 ? [] : FindSeparatePaths(graph, input, output, amount / 5, maxHops, Usable, ct);
            paths = RouteSearch.Find(graph, input, output, amount, maxHops, SearchPaths, Usable, ct)
                .Concat(separate.SelectMany(x => x))
                .DistinctBy(path => path.Key)
                .Where(path => !IsBlocked(path.Key))
                .ToArray();
            var leaders = paths.OrderByDescending(path => Net(path, path.Simulate(amount))).Take(10)
                .Concat(paths.Where(path => path.IsAlcorOnly).OrderByDescending(path => path.Simulate(amount)).Take(4))
                .Concat(paths.Where(path => !path.IsAlcorOnly).OrderByDescending(path => path.Simulate(amount)).Take(4))
                .Concat(separate.SelectMany(x => x.Take(2)))
                .SelectMany(path => path.Hops.Select(hop => hop.Slot));
            if (!await source.RefreshAsync(leaders, maxAge, ct)) break;
        }

        return paths.Where(path => path.IsExact)
            .Select(path => path with { GrossOut = path.Simulate(amount) })
            .Where(path => path.GrossOut > 0 && path.Hops.Length * 22 + 60 < MaxMemoLength)
            .OrderByDescending(path => path.GrossOut)
            .ToArray();
    }

    /// <summary>
    /// Groups of routes for part of a trade, each avoiding the pools of the best route in the groups before it. The top
    /// routes of one search are mostly variations around the same deep pool, which leaves nothing to split over.
    /// </summary>
    private List<IReadOnlyList<RoutePath>> FindSeparatePaths(
        PoolGraph graph, string input, string output, long amount, int maxHops, Func<LiquidityPool, bool> usable, CancellationToken ct)
    {
        var groups = new List<IReadOnlyList<RoutePath>>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        while (groups.Count < SeparateGroups)
        {
            var group = RouteSearch.Find(graph, input, output, amount, maxHops, SearchPaths / 2, pool => !used.Contains(pool.Key) && usable(pool), ct)
                .Where(path => !IsBlocked(path.Key))
                .OrderByDescending(path => Net(path, path.GrossOut))
                .ToArray();
            if (group.Length == 0) break;
            groups.Add(group);
            used.UnionWith(group[0].Hops.Select(hop => hop.Pool.Key));
        }

        return groups;
    }

    private bool IsUsable(LiquidityPool pool)
        => !IsBlocked(pool.Key) && !IsBlocked(pool.TokenA.Id) && !IsBlocked(pool.TokenB.Id) && !source.IsExcluded(pool.TokenA) && !source.IsExcluded(pool.TokenB);

    private bool IsBlocked(string key)
    {
        if (!blocked.TryGetValue(key, out var until)) return false;
        if (until > DateTimeOffset.UtcNow) return true;
        blocked.TryRemove(key, out _);
        return false;
    }

    private long Net(RoutePath path, long gross) => path.IsAlcorOnly ? gross : AfterFee(gross);

    private long AfterFee(long gross) => gross - (long)((Int128)gross * FeeBps / 10_000);

    private PlannedLeg Leg(RoutePath path, long amount, long gross)
        => new(path, path.IsAlcorOnly ? AlcorContract : settings.Value.ContractAccount, amount, gross, Net(path, gross));

    private RoutePlan Plan(RoutePath path, long amount, string contract)
    {
        var gross = path.Simulate(amount);
        var net = contract == AlcorContract ? gross : AfterFee(gross);
        return new RoutePlan([new PlannedLeg(path, contract, amount, gross, net)], net, false);
    }
}
