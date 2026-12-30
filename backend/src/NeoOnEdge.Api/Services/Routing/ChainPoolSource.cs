using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NeoOnEdge.Core.Configuration;
using NeoOnEdge.Core.Data;

namespace NeoOnEdge.Api.Services.Routing;

/// <summary>
/// Keeps every Alcor, Defibox, Taco and NeftyBlocks pool in memory, read from the contracts' own tables.
/// The full set is refreshed in the background; the pools a quote is about to use are re-read on demand.
/// </summary>
public sealed class ChainPoolSource(
    WaxRpc rpc,
    IServiceScopeFactory scopes,
    IOptions<AppSettings> settings,
    ILogger<ChainPoolSource> log) : BackgroundService
{
    private static readonly TimeSpan TickFreshness = TimeSpan.FromSeconds(90);
    private static readonly (string Src, string Code, string Table)[] Tables =
    [
        ("a2", "swap.alcor", "pools"), ("d", "swap.box", "pairs"), ("t", "swap.taco", "pairs"), ("n", "swap.nefty", "pairs")
    ];

    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, DateTimeOffset> readAt = new(StringComparer.Ordinal);
    private volatile PoolGraph graph = new(new Dictionary<string, PoolSlot>());
    private volatile HashSet<string> excludedTokenIds = new(StringComparer.OrdinalIgnoreCase);

    public PoolGraph Graph => graph;
    public bool IsReady => ready.Task.IsCompleted;

    public Task WaitUntilReadyAsync(CancellationToken ct) => ready.Task.WaitAsync(ct);

    public bool IsExcluded(ChainToken token) => excludedTokenIds.Contains(token.Id);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(settings.Value.ChainPoolRefreshSeconds, 15, 3_600));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await LoadExcludedTokensAsync(ct);
                await RefreshAllAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Refreshing the on-chain pools failed");
            }

            await Task.Delay(IsReady ? interval : TimeSpan.FromSeconds(5), ct);
        }
    }

    public async Task RefreshAllAsync(CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var startedAt = DateTimeOffset.UtcNow;
        var previous = graph.Slots;
        var slots = new Dictionary<string, PoolSlot>(StringComparer.Ordinal);
        var results = await Task.WhenAll(Tables.Select(async table =>
        {
            try
            {
                return (table.Src, Pools: await ReadTableAsync(table.Src, table.Code, table.Table, ct));
            }
            catch (WaxRpcException ex)
            {
                log.LogWarning("Keeping the previous {Contract} pools: {Error}", table.Code, ex.Message);
                return (table.Src, Pools: (List<LiquidityPool>?)null);
            }
        }));

        foreach (var (src, pools) in results)
        {
            if (pools is null)
            {
                foreach (var (key, slot) in previous.Where(x => x.Value.Current.Src == src)) slots[key] = slot;
                continue;
            }

            foreach (var pool in pools)
            {
                if (previous.TryGetValue(pool.Key, out var slot)) slot.Current = KeepTicks(pool, slot.Current);
                else slot = new PoolSlot(pool);
                slots[pool.Key] = slot;
                readAt[pool.Key] = startedAt;
            }
        }

        if (slots.Count == 0) throw new WaxRpcException("No pools could be read from the chain.");
        graph = new PoolGraph(slots);
        // Without Alcor the graph would rank everything against nothing, so wait for it before serving quotes.
        if (slots.Values.Any(x => x.Current.Src == "a2")) ready.TrySetResult();
        log.LogInformation(
            "Loaded {PoolCount} on-chain pools and {TokenCount} tokens in {ElapsedMs} ms ({Sources})",
            slots.Count, graph.Tokens.Count, watch.ElapsedMilliseconds,
            string.Join(", ", slots.Values.GroupBy(x => x.Current.Src).Select(x => $"{x.Key}={x.Count()}")));
    }

    /// <summary>Re-reads pools older than <paramref name="maxAge"/> and loads missing Alcor ticks. True when anything was read.</summary>
    public async Task<bool> RefreshAsync(IEnumerable<PoolSlot> slots, TimeSpan maxAge, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var stale = slots.Distinct()
            .Where(slot => !readAt.TryGetValue(slot.Current.Key, out var at) || now - at > maxAge || !slot.Current.IsExact)
            .ToArray();
        await Task.WhenAll(stale.Select(slot => RefreshSlotAsync(slot, ct)));
        return stale.Length > 0;
    }

    private async Task RefreshSlotAsync(PoolSlot slot, CancellationToken ct)
    {
        var known = slot.Current;
        var (_, code, table) = Tables.First(x => x.Src == known.Src);
        var key = known.Src is "a2" or "d" ? known.PairId : SymbolCodeKey(known.PairId);
        var (rows, _) = await rpc.GetRowsAsync(code, code, table, key, key, 1, ct);
        var pool = rows.Length == 0 ? null : ParsePool(known.Src, rows[0]);
        if (pool is null)
        {
            // Emptied or closed since the last full refresh: make it quote zero until it is dropped.
            slot.Current = new ConstantProductPool(known.Src, known.PairId, known.TokenA, known.TokenB, 0, 0);
            readAt[known.Key] = DateTimeOffset.UtcNow;
            return;
        }

        pool = KeepTicks(pool, known);
        if (pool is AlcorPool alcor &&
            (alcor.Ticks is null || DateTimeOffset.UtcNow - alcor.TicksLoadedAt > TickFreshness ||
             (known is AlcorPool before && before.Tick == alcor.Tick && before.Liquidity != alcor.Liquidity)))
        {
            pool = alcor with { Ticks = await ReadTicksAsync(alcor.PairId, ct), TicksLoadedAt = DateTimeOffset.UtcNow };
        }

        slot.Current = pool;
        readAt[pool.Key] = DateTimeOffset.UtcNow;
    }

    private async Task<PoolTick[]> ReadTicksAsync(string pairId, CancellationToken ct)
    {
        var ticks = new List<PoolTick>();
        string? next = null;
        do
        {
            var (rows, nextKey) = await rpc.GetRowsAsync("swap.alcor", pairId, "ticks", next, null, 1000, ct);
            ticks.AddRange(rows.Select(row =>
            {
                var id = row.GetProperty("id").GetInt32();
                return new PoolTick(id, ReadInteger(row.GetProperty("liquidityNet")), TickMath.SqrtPriceAtTick(id));
            }));
            next = nextKey;
        } while (next is not null);

        return ticks.DistinctBy(x => x.Id).OrderBy(x => x.Id).ToArray();
    }

    private async Task<List<LiquidityPool>?> ReadTableAsync(string src, string code, string table, CancellationToken ct)
    {
        var pools = new List<LiquidityPool>();
        string? next = null;
        do
        {
            var (rows, nextKey) = await rpc.GetRowsAsync(code, code, table, next, null, 1000, ct);
            pools.AddRange(rows.Select(row => ParsePool(src, row)).OfType<LiquidityPool>());
            next = nextKey;
        } while (next is not null);

        // A Taco swap names only the token it wants, so with two pools for the same pair the contract decides which one is used.
        return src != "t" ? pools : pools
            .GroupBy(pool => string.CompareOrdinal(pool.TokenA.Id, pool.TokenB.Id) < 0 ? (pool.TokenA.Id, pool.TokenB.Id) : (pool.TokenB.Id, pool.TokenA.Id))
            .Where(group => group.Count() == 1)
            .Select(group => group.First())
            .ToList();
    }

    private async Task LoadExcludedTokensAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.RouteExcludedTokens.AsNoTracking().Select(x => new { x.Contract, x.Symbol }).ToListAsync(ct);
            excludedTokenIds = rows.Select(x => $"{x.Symbol.Trim().ToLowerInvariant()}-{x.Contract.Trim()}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Could not refresh the excluded-token list; keeping the previous one");
        }
    }

    private static LiquidityPool KeepTicks(LiquidityPool fresh, LiquidityPool known)
        => fresh is AlcorPool alcor && known is AlcorPool { Ticks: not null } before
            ? alcor with { Ticks = before.Ticks, TicksLoadedAt = before.TicksLoadedAt }
            : fresh;

    internal static LiquidityPool? ParsePool(string src, JsonElement row)
    {
        if (row.TryGetProperty("active", out var active) && !IsTrue(active)) return null;

        switch (src)
        {
            case "a2":
            {
                var liquidity = ReadInteger(row.GetProperty("liquidity"));
                var slot = row.GetProperty("currSlot");
                var a = ReadExtendedAsset(row.GetProperty("tokenA"));
                var b = ReadExtendedAsset(row.GetProperty("tokenB"));
                // Liquidity can be zero at the current price and exist further out; no balance means no pool.
                if (a.Raw <= 0 && b.Raw <= 0) return null;
                return new AlcorPool(
                    ReadInteger(row.GetProperty("id")).ToString(CultureInfo.InvariantCulture), a.Token, b.Token, a.Raw, b.Raw,
                    row.GetProperty("fee").GetInt32(), ReadInteger(slot.GetProperty("sqrtPriceX64")),
                    slot.GetProperty("tick").GetInt32(), liquidity);
            }
            case "d":
            {
                var a = ReadAsset(row.GetProperty("reserve0").GetString()!, row.GetProperty("token0").GetProperty("contract").GetString()!);
                var b = ReadAsset(row.GetProperty("reserve1").GetString()!, row.GetProperty("token1").GetProperty("contract").GetString()!);
                return Create(ReadInteger(row.GetProperty("id")).ToString(CultureInfo.InvariantCulture), a, b);
            }
            case "t":
                return Create(row.GetProperty("id").GetString()!, ReadExtendedAsset(row.GetProperty("pool1")), ReadExtendedAsset(row.GetProperty("pool2")));
            case "n":
                return Create(row.GetProperty("code").GetString()!, ReadExtendedAsset(row.GetProperty("reserve0")), ReadExtendedAsset(row.GetProperty("reserve1")));
            default:
                return null;
        }

        LiquidityPool? Create(string id, (ChainToken Token, long Raw) a, (ChainToken Token, long Raw) b)
            => a.Raw > 0 && b.Raw > 0 ? new ConstantProductPool(src, id, a.Token, b.Token, a.Raw, b.Raw) : null;
    }

    private static bool IsTrue(JsonElement value)
        => value.ValueKind == JsonValueKind.True || (value.ValueKind == JsonValueKind.Number && value.GetInt32() != 0);

    private static BigInteger ReadInteger(JsonElement value)
        => BigInteger.Parse(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText(), CultureInfo.InvariantCulture);

    private static (ChainToken Token, long Raw) ReadExtendedAsset(JsonElement value)
        => ReadAsset(value.GetProperty("quantity").GetString()!, value.GetProperty("contract").GetString()!);

    internal static (ChainToken Token, long Raw) ReadAsset(string asset, string contract)
    {
        var space = asset.IndexOf(' ');
        var amount = asset[..space];
        var dot = amount.IndexOf('.');
        var precision = dot < 0 ? 0 : amount.Length - dot - 1;
        return (ChainToken.Create(asset[(space + 1)..], contract, precision),
            long.Parse(amount.Replace(".", ""), CultureInfo.InvariantCulture));
    }

    private static string SymbolCodeKey(string code)
    {
        Span<byte> bytes = stackalloc byte[8];
        bytes.Clear();
        Encoding.ASCII.GetBytes(code, bytes);
        return BitConverter.ToUInt64(bytes).ToString(CultureInfo.InvariantCulture);
    }
}
