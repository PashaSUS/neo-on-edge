using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using NeoOnEdge.Api.Services.Routing;
using NeoOnEdge.Core.Data;
using NeoOnEdge.Core.Services;
using StackExchange.Redis;

namespace NeoOnEdge.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public sealed class MarketsController(AppDbContext db, IConnectionMultiplexer redis, ChainPoolSource pools) : ControllerBase
{
    /// GET /api/markets — every pair traded in the last 24 hours, one row per pair
    [HttpGet]
    public async Task<IActionResult> GetMarkets([FromQuery] string? src = null, CancellationToken ct = default)
    {
        var markets = await db.GetMarketSummariesAsync(Since(), string.IsNullOrWhiteSpace(src) ? null : src, null, ct);
        return Ok(markets
            .OrderByDescending(x => x.TradeCount).ThenByDescending(x => x.LastTrade)
            .Select(x => new
            {
                x.Src, x.PairId, x.TokenA, x.TokenB, x.VolumeA, x.VolumeB, x.TradeCount, x.LastTrade,
                TokenAId = TokenId(x, x.TokenA), TokenBId = TokenId(x, x.TokenB)
            }));
    }

    /// GET /api/markets/{src}/{pairId}/stats
    [HttpGet("{src}/{pairId}/stats")]
    public async Task<IActionResult> GetStats(string src, string pairId, CancellationToken ct = default)
    {
        var cached = await redis.GetDatabase().StringGetAsync($"stats:v2:{src}:{pairId}");
        if (cached.HasValue)
            return Ok(JsonSerializer.Deserialize<MarketSummary>(cached.ToString(), JsonSerializerOptions.Web));

        var market = (await db.GetMarketSummariesAsync(Since(), src, pairId, ct)).MaxBy(x => x.TradeCount);
        return market is null ? NotFound(new { message = "No trades in the last 24 hours." }) : Ok(market);
    }

    /// <summary>Trades carry only symbols, which many contracts share; the pool itself knows the contract.</summary>
    private string? TokenId(MarketSummary market, string symbol)
        => pools.Graph.Slots.TryGetValue($"{market.Src}:{market.PairId}", out var slot)
            ? new[] { slot.Current.TokenA, slot.Current.TokenB }.FirstOrDefault(token => token.Symbol == symbol)?.Id
            : null;

    private static long Since() => DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeMilliseconds();
}
