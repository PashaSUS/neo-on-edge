using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using NeoOnEdge.Core.Data;
using StackExchange.Redis;
using System.Text.Json;

namespace NeoOnEdge.Workers;

/// <summary>
/// Computes and broadcasts 24-hour statistics for every pair.
/// Stats are published to Redis and served by the REST API from cache.
/// </summary>
public sealed class StatsWorker : BackgroundService
{
    private readonly ILogger<StatsWorker> _log;
    private readonly IServiceScopeFactory _scopes;
    private readonly IDatabase _cache;
    private readonly ISubscriber _pub;

    public StatsWorker(
        ILogger<StatsWorker> log,
        IServiceScopeFactory scopes,
        IConnectionMultiplexer redis)
    {
        _log    = log;
        _scopes = scopes;
        _cache  = redis.GetDatabase();
        _pub    = redis.GetSubscriber();
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await ComputeStats(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { _log.LogError(ex, "StatsWorker error"); }
            await Task.Delay(TimeSpan.FromMinutes(1), ct);
        }
    }

    private async Task ComputeStats(CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        long since = DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeMilliseconds();

        foreach (var row in await db.GetMarketSummariesAsync(since, null, null, ct))
        {
            var json = JsonSerializer.Serialize(row, JsonSerializerOptions.Web);
            await _cache.StringSetAsync($"stats:v2:{row.Src}:{row.PairId}", json, TimeSpan.FromMinutes(5));
            _pub.Publish(RedisChannel.Literal($"stats_update:{row.Src}:{row.PairId}"), json);
        }
    }
}
