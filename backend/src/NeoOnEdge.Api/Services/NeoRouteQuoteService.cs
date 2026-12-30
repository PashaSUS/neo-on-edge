using System.Globalization;
using NeoOnEdge.Api.Services.Routing;
using NeoOnEdge.Core.Configuration;
using Microsoft.Extensions.Options;

namespace NeoOnEdge.Api.Services;

/// <summary>Turns engine plans into the quotes and transfer memos that the API returns.</summary>
public sealed class NeoRouteQuoteService(RouteEngine engine, IOptions<AppSettings> settings)
{
    /// <param name="amount">Raw input, scaled by <paramref name="inputPrecision"/>.</param>
    public async Task<SwapRouteQuote> GetQuoteAsync(
        string inputId, string outputId, long amount, int? inputPrecision, string receiver, decimal slippagePercent, int maxHops, CancellationToken ct)
    {
        inputId = NormalizeId(inputId);
        outputId = NormalizeId(outputId);
        await engine.WaitUntilReadyAsync(ct);

        // The chain decides the precision. A caller with an outdated one still gets a quote for the amount it meant.
        if (engine.FindToken(inputId) is { } known && inputPrecision is { } claimed && claimed != known.Precision)
        {
            var scaled = amount * Pow10(known.Precision) / Pow10(claimed);
            if (scaled is < 1 or > long.MaxValue) return Empty("The amount is outside this token's range.");
            amount = (long)scaled;
        }

        var result = await engine.CompareAsync(inputId, outputId, amount, maxHops, verify: true, ct);
        if (result.Input is not { } input || result.Output is not { } output) return Empty(result.NeoReason);

        var alcor = result.Alcor is { } a ? BuildAlcor(a) : null;
        var neo = result.Neo is { } n ? BuildNeo(n) : null;
        var split = result.Split is { } s ? BuildSplit(s) : null;
        var best = new[] { ("alcor", result.Alcor?.NetOut ?? 0), ("neo", result.Neo?.NetOut ?? 0), ("split", result.Split?.NetOut ?? 0) }
            .MaxBy(x => x.Item2);
        return new SwapRouteQuote(
            alcor, neo, split, result.NeoReason, result.SplitReason, best.Item2 > 0 ? best.Item1 : "none", input.Precision, output.Precision);

        long Minimum(long netOut) => Math.Max(1, (long)Math.Floor(netOut * (1 - Math.Clamp(slippagePercent, 0, 50) / 100m)));

        AlcorQuote BuildAlcor(RoutePlan plan)
        {
            var leg = plan.Legs[0];
            var minimum = Minimum(plan.NetOut);
            var fees = PoolFees(leg);
            return new AlcorQuote(
                leg.Path.Hops.Select(hop => int.Parse(hop.Pool.PairId, CultureInfo.InvariantCulture)).ToArray(),
                engine.BuildMemo(leg, output, minimum, receiver), receiver, input.Format(amount), output.Format(plan.NetOut), output.Format(minimum),
                input.Format(amount), PriceImpact(leg), fees, 0, fees, Steps(leg), [], plan.Verified);
        }

        NeoRouteResult BuildNeo(RoutePlan plan)
        {
            var leg = plan.Legs[0];
            var minimum = Minimum(plan.NetOut);
            var first = leg.Path.Hops[0].Pool;
            var fees = PoolFees(leg);
            return new NeoRouteResult(
                first.Src, first.PairId, output.Format(plan.NetOut), output.Format(minimum), engine.BuildMemo(leg, output, minimum, receiver),
                receiver, leg.Contract, engine.FeeBps, fees, fees + engine.FeeBps, output.Format(leg.GrossOut - leg.NetOut), PriceImpact(leg), Steps(leg), plan.Verified);
        }

        NeoSplitRouteResult BuildSplit(RoutePlan plan)
        {
            var legs = plan.Legs.Select(leg =>
            {
                var minimum = Minimum(leg.NetOut);
                var protocol = leg.Contract == settings.Value.ContractAccount ? engine.FeeBps : 0;
                var fees = PoolFees(leg);
                return (Minimum: minimum, Result: new NeoSplitRouteLeg(
                    protocol > 0 ? "neo" : "alcor",
                    string.Join(" + ", leg.Path.Hops.Select(hop => SourceLabel(hop.Pool.Src)).Distinct()),
                    leg.Contract, receiver, engine.BuildMemo(leg, output, minimum, receiver), leg.AmountIn, input.Format(leg.AmountIn),
                    output.Format(leg.NetOut), output.Format(minimum), leg.Path.Hops.Length, Steps(leg), protocol, fees, fees + protocol,
                    output.Format(leg.GrossOut - leg.NetOut)));
            }).ToArray();
            var weightedFee = legs.Sum(leg => (decimal)leg.Result.InputRaw / amount * leg.Result.TotalFeeBps);
            return new NeoSplitRouteResult(
                output.Format(plan.NetOut), output.Format(legs.Sum(leg => leg.Minimum)), receiver, legs.Select(leg => leg.Result).ToArray(),
                (int)Math.Round(weightedFee), "multi-action", plan.Verified);
        }
    }

    public static string SourceLabel(string src) => src switch
    {
        "a2" => "Alcor",
        "d" => "Defibox",
        "t" => "Taco",
        "n" => "NeftyBlocks",
        _ => src.ToUpperInvariant()
    };

    private static SwapRouteQuote Empty(string? reason) => new(null, null, null, reason, reason, "none", null, null);

    private static int PoolFees(PlannedLeg leg) => (int)Math.Round(leg.Path.Hops.Sum(hop => hop.Pool.FeeBps));

    private static NeoRouteStep[] Steps(PlannedLeg leg)
        => leg.Path.Hops.Select(hop => new NeoRouteStep(hop.Pool.Src, hop.Pool.PairId, hop.From.Symbol, hop.To.Symbol, hop.From.Id, hop.To.Id)).ToArray();

    /// <summary>How far the average price is below the price for a tiny trade, in percent, without fees.</summary>
    private static string PriceImpact(PlannedLeg leg)
    {
        var spot = leg.Path.Hops.Aggregate(1d, (rate, hop) => rate * hop.Pool.SpotRate(hop.AToB));
        var ideal = leg.AmountIn * spot;
        var impact = ideal > 0 ? Math.Clamp((1 - leg.GrossOut / ideal) * 100, 0, 100) : 0;
        return impact.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static string NormalizeId(string id)
    {
        id = id.Trim();
        var dash = id.IndexOf('-');
        return dash > 0 ? id[..dash].ToLowerInvariant() + id[dash..] : id.ToLowerInvariant();
    }

    private static decimal Pow10(int exponent)
    {
        var result = 1m;
        for (var i = 0; i < Math.Clamp(exponent, 0, 18); i++) result *= 10;
        return result;
    }
}

public sealed record SwapRouteQuote(
    AlcorQuote? Alcor, NeoRouteResult? Neo, NeoSplitRouteResult? Split, string? NeoReason, string? SplitReason, string Best,
    int? InputPrecision, int? OutputPrecision);

/// <summary>Alcor-only route computed from the chain; field names follow Alcor's own router API.</summary>
public sealed record AlcorQuote(
    int[] Route, string Memo, string Receiver, string Input, string Output, string MinReceived, string MaxSent, string PriceImpact,
    int LiquidityProviderFeeBps, int ProtocolFeeBps, int TotalFeeBps, IReadOnlyList<NeoRouteStep> Steps, object[] Swaps, bool Verified);

public sealed record NeoRouteResult(
    string Src, string PairId, string Output, string MinReceived, string Memo, string Receiver, string ContractAccount,
    int ProtocolFeeBps, int LiquidityProviderFeeBps, int TotalFeeBps, string EstimatedProtocolFee, string PriceImpact,
    IReadOnlyList<NeoRouteStep> Steps, bool Verified);

public sealed record NeoSplitRouteResult(
    string Output, string MinReceived, string Receiver, IReadOnlyList<NeoSplitRouteLeg> Legs, int TotalFeeBps, string Execution, bool Verified);

public sealed record NeoSplitRouteLeg(
    string Source, string Label, string Contract, string Receiver, string Memo, long InputRaw, string InputAmount, string Output,
    string MinReceived, int Hops, IReadOnlyList<NeoRouteStep> Steps, int ProtocolFeeBps, int LiquidityProviderFeeBps, int TotalFeeBps,
    string EstimatedProtocolFee);

public sealed record NeoRouteStep(string Src, string PairId, string FromSymbol, string ToSymbol, string FromId, string ToId);
