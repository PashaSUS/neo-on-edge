using Microsoft.EntityFrameworkCore;
using NeoOnEdge.Core.Services;

namespace NeoOnEdge.Core.Data;

public static class MarketQueries
{
    /// <summary>Totals per pair since a moment, over the pools and the Alcor order book. Filters are optional.</summary>
    public static async Task<IReadOnlyList<MarketSummary>> GetMarketSummariesAsync(
        this AppDbContext db, long since, string? src, string? pairId, CancellationToken ct)
    {
        var rows = new List<DirectedVolume>();
        if (src is not ("a2" or "ad"))
        {
            rows.AddRange(await db.SwapOrders.AsNoTracking()
                .Where(x => x.UpdatedAtTime >= since && (src == null || x.Src == src) && (pairId == null || x.PairId == pairId))
                .GroupBy(x => new { x.Src, x.PairId, x.CodeIn, x.CodeOut })
                .Select(g => new DirectedVolume(
                    g.Key.Src, g.Key.PairId, g.Key.CodeIn, g.Key.CodeOut,
                    g.Sum(x => x.AmountIn), g.Sum(x => x.AmountOut), g.Count(), g.Max(x => x.UpdatedAtTime)))
                .ToListAsync(ct));
        }

        if (src is null or "a2")
        {
            rows.AddRange(await db.SwapV3Orders.AsNoTracking()
                .Where(x => x.UpdatedAtTime >= since && (pairId == null || x.PairId == pairId))
                .GroupBy(x => new { x.Src, x.PairId, x.CodeIn, x.CodeOut })
                .Select(g => new DirectedVolume(
                    g.Key.Src, g.Key.PairId, g.Key.CodeIn, g.Key.CodeOut,
                    g.Sum(x => x.AmountIn), g.Sum(x => x.AmountOut), g.Count(), g.Max(x => x.UpdatedAtTime)))
                .ToListAsync(ct));
        }

        if (src is null or "ad")
        {
            long? marketId = long.TryParse(pairId, out var parsed) ? parsed : null;
            if (pairId is null || marketId is not null)
            {
                var orderBook = await db.MarketMatches.AsNoTracking()
                    .Where(x => x.UpdatedAtTime >= since && x.CodeAsk != "" && x.CodeBid != "" && (marketId == null || x.MarketId == marketId))
                    .GroupBy(x => new { x.Src, x.MarketId, x.CodeAsk, x.CodeBid })
                    .Select(g => new
                    {
                        g.Key, Ask = g.Sum(x => x.AmountAsk), Bid = g.Sum(x => x.AmountBid),
                        Count = g.Count(), Last = g.Max(x => x.UpdatedAtTime)
                    })
                    .ToListAsync(ct);
                rows.AddRange(orderBook.Select(x => new DirectedVolume(
                    x.Key.Src, x.Key.MarketId.ToString(), x.Key.CodeAsk, x.Key.CodeBid, x.Ask, x.Bid, x.Count, x.Last)));
            }
        }

        return MarketSummary.Merge(rows).ToArray();
    }
}
