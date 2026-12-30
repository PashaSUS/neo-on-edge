namespace NeoOnEdge.Core.Services;

/// <summary>
/// Gives every pair one fixed direction. Trades arrive as "in → out" in both directions, so without this a pair shows
/// up twice in the market list and its chart jumps between a price and its inverse.
/// </summary>
public static class PairOrientation
{
    /// <summary>True when <paramref name="codeIn"/> is the base token, so the price is out / in.</summary>
    public static bool IsForward(string codeIn, string codeOut)
    {
        var rankIn = QuoteRank(codeIn);
        var rankOut = QuoteRank(codeOut);
        return rankIn != rankOut ? rankIn > rankOut : string.CompareOrdinal(codeIn, codeOut) < 0;
    }

    private static int QuoteRank(string code) => code.ToUpperInvariant() switch
    {
        "USDT" or "USDC" or "WAXUSDC" or "WAXUSDT" => 0,
        "WAX" => 1,
        _ => 2
    };
}

/// <summary>One traded direction of a pair as grouped by the database.</summary>
public sealed record DirectedVolume(
    string Src, string PairId, string CodeIn, string CodeOut, decimal AmountIn, decimal AmountOut, int TradeCount, long LastTrade);

/// <summary>24-hour totals of a pair: TokenA is the base, TokenB the quote.</summary>
public sealed record MarketSummary(
    string Src, string PairId, string TokenA, string TokenB, decimal VolumeA, decimal VolumeB, int TradeCount, long LastTrade)
{
    public static IEnumerable<MarketSummary> Merge(IEnumerable<DirectedVolume> rows)
        => rows
            .Select(x => PairOrientation.IsForward(x.CodeIn, x.CodeOut)
                ? new MarketSummary(x.Src, x.PairId, x.CodeIn, x.CodeOut, x.AmountIn, x.AmountOut, x.TradeCount, x.LastTrade)
                : new MarketSummary(x.Src, x.PairId, x.CodeOut, x.CodeIn, x.AmountOut, x.AmountIn, x.TradeCount, x.LastTrade))
            .GroupBy(x => (x.Src, x.PairId, x.TokenA, x.TokenB))
            .Select(g => new MarketSummary(
                g.Key.Src, g.Key.PairId, g.Key.TokenA, g.Key.TokenB,
                g.Sum(x => x.VolumeA), g.Sum(x => x.VolumeB), g.Sum(x => x.TradeCount), g.Max(x => x.LastTrade)));
}
