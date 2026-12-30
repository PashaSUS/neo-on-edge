using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using NeoOnEdge.Api.Services.Routing;
using NeoOnEdge.Core.Configuration;
using NeoOnEdge.Core.Data;
using StackExchange.Redis;

namespace NeoOnEdge.Api.Services;

/// <summary>
/// Looks for WAX → … → WAX round trips. Every round trip is a single swap.neo transfer whose minimum return is the
/// input plus the required profit, so the chain either completes it at a profit or reverts it completely.
/// </summary>
public sealed class ArbitrageScannerWorker(
    ILogger<ArbitrageScannerWorker> log,
    IServiceScopeFactory scopes,
    IOptions<AppSettings> settings,
    IConnectionMultiplexer redis,
    IHttpClientFactory httpFactory,
    RouteEngine engine,
    ArbitrageExecutionService execution,
    ArbitrageScannerState state) : BackgroundService
{
    private const string WaxId = "wax-eosio.token";
    private const int SearchRounds = 8;
    private const int CandidatesPerRound = 25;
    private static readonly TimeSpan SearchBudget = TimeSpan.FromSeconds(40);
    private const int ComparisonsPerScan = 20;
    private const decimal ComparisonWax = 100m;

    private readonly IDatabase cache = redis.GetDatabase();
    private int comparisonOffset;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var cfg = settings.Value;
        var intervalSeconds = Math.Clamp(cfg.ArbitrageScanIntervalSeconds, 60, 86_400);
        var discord = !string.IsNullOrWhiteSpace(cfg.ArbitrageDiscordWebhookUrl);
        state.MarkConfigured(cfg.ArbitrageScannerEnabled, discord, cfg.ArbitrageExecutionEnabled, execution.IsConfigured, intervalSeconds);

        if (!cfg.ArbitrageScannerEnabled)
        {
            log.LogInformation("Arbitrage scanner is disabled");
            state.MarkSkipped("Scanner is disabled by configuration.");
            return;
        }

        if (cfg.ArbitrageExecutionEnabled && !execution.IsConfigured)
        {
            log.LogError("Automatic arbitrage execution is enabled but the account or executor secret is missing");
            state.MarkSkipped("Automatic execution is enabled but the account or executor secret is missing.");
            return;
        }

        log.LogInformation(
            "Arbitrage scanner starting: every {IntervalSeconds}s, discord={Discord}, execution={Execution}, maxExecutionWax={MaxExecutionWax}",
            intervalSeconds, discord, cfg.ArbitrageExecutionEnabled, cfg.ArbitrageMaxExecutionWax);
        if (cfg.ArbitrageExecutionEnabled)
            state.MarkExecutorPreflight(await execution.GetExecutorPreflightAsync(forceRefresh: true, ct));

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
        do
        {
            try
            {
                await RunScanAsync(cfg, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                state.MarkScanFailed(ex);
                log.LogError(ex, "Arbitrage scan failed");
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task RunScanAsync(AppSettings cfg, CancellationToken ct)
    {
        await engine.WaitUntilReadyAsync(ct);
        var wax = engine.FindToken(WaxId) ?? throw new InvalidOperationException("No WAX pool was found on the chain.");
        state.MarkScanStarted();

        var stats = new ScanStats();
        var executing = cfg.ArbitrageExecutionEnabled && execution.IsConfigured;
        var maxWax = Math.Max(0.00000001m, executing ? Math.Min(cfg.ArbitrageMaxInputWax, cfg.ArbitrageMaxExecutionWax) : cfg.ArbitrageMaxInputWax);
        if (executing)
        {
            // The dry run spends the account's own WAX, so never look for trades it could not pay for.
            var balance = await execution.GetBalanceAsync(wax, ct);
            maxWax = Math.Min(maxWax, balance);
            if (maxWax <= 0)
            {
                state.MarkSkipped($"{cfg.ArbitrageAccount} holds no WAX to trade with.");
                return;
            }
        }

        var opportunities = await FindOpportunitiesAsync(cfg, wax, ToRaw(maxWax), executing, stats, ct);
        var result = await TryExecuteAsync(cfg, wax, opportunities, executing, ct);
        try
        {
            await CompareWithAlcorAsync(cfg, wax, stats, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Only statistics: it must not hide the outcome of the scan or of a trade.
            log.LogWarning(ex, "Comparing routes with Alcor failed");
        }

        if (opportunities.Count > 0) await PostOpportunitiesAsync(cfg, wax, opportunities, result, ct);
        else await PostHeartbeatAsync(cfg, executing, stats, ct);

        state.MarkScanCompleted(
            stats.Candidates, stats.Lookups, stats.Candidates, opportunities.Count, stats.Rejected,
            stats.Compared, stats.NeoBetter, stats.BestImprovement, stats.BestComparison);
        log.LogInformation(
            "Arbitrage scan done: candidates={Candidates}, rejectedBySimulation={Rejected}, confirmed={Confirmed}, compared={Compared}, neoBetter={NeoBetter}, bestImprovement={BestImprovement}% ({BestComparison}). {Result}",
            stats.Candidates, stats.Rejected, opportunities.Count, stats.Compared, stats.NeoBetter,
            stats.BestImprovement, stats.BestComparison, result.Summary);
    }

    private async Task<IReadOnlyList<Opportunity>> FindOpportunitiesAsync(
        AppSettings cfg, ChainToken wax, long maxRaw, bool executing, ScanStats stats, CancellationToken ct)
    {
        var confirmed = new Dictionary<string, Opportunity>(StringComparer.Ordinal);
        var avoid = new HashSet<string>(StringComparer.Ordinal);
        var started = DateTimeOffset.UtcNow;
        for (var round = 0; round < SearchRounds && DateTimeOffset.UtcNow - started < SearchBudget; round++)
        {
            var plans = new List<RoutePlan>();
            foreach (var probe in ProbeAmounts(cfg, maxRaw))
            {
                stats.Lookups++;
                plans.AddRange(await engine.FindCyclesAsync(WaxId, probe, cfg.ArbitrageMaxHops, avoid, ct));
            }

            var candidates = plans
                .GroupBy(plan => plan.Legs[0].Path.Key)
                .Where(group => !confirmed.ContainsKey(group.Key))
                .Select(group => BestSize(group.MaxBy(Profit)!, maxRaw))
                .Where(plan => Profit(plan) >= RequiredProfit(cfg, plan.Legs[0].AmountIn))
                .OrderByDescending(Profit)
                .Take(CandidatesPerRound)
                .ToArray();
            if (candidates.Length == 0) break;
            stats.Candidates += candidates.Length;

            var rejected = 0;
            foreach (var plan in candidates)
            {
                if (engine.IsBlocked(plan) || plan.Legs[0].Path.Hops.Any(hop => avoid.Contains(hop.Pool.Key))) continue; // shares a pool or token that just failed
                var minimum = plan.Legs[0].AmountIn + RequiredProfit(cfg, plan.Legs[0].AmountIn);
                var check = await engine.VerifyAsync(wax, wax, plan, minimum, executing ? cfg.ArbitrageAccount : null, ct);
                if (check.Status == VerificationStatus.Confirmed)
                {
                    confirmed[plan.Legs[0].Path.Key] = new Opportunity(plan, minimum, check.Received);
                }
                else if (check.Status == VerificationStatus.Rejected)
                {
                    rejected++;
                    avoid.UnionWith(await engine.BlockAsync(plan, check.Reason, ct));
                }
            }

            stats.Rejected += rejected;
            // Rejected pools are blocked now; look again in case they were hiding real opportunities.
            if (rejected == 0) break;
        }

        return confirmed.Values.OrderByDescending(x => x.Profit).Take(Math.Clamp(cfg.ArbitrageAlertTopCount, 1, 25)).ToArray();
    }

    /// <summary>Profit over size has a single peak on one route, so a ternary search finds the best amount.</summary>
    private RoutePlan BestSize(RoutePlan plan, long maxRaw)
    {
        long low = 1, high = maxRaw;
        var best = plan;
        for (var i = 0; i < 40 && high - low > 1000; i++)
        {
            var left = engine.Resize(plan, low + (high - low) / 3);
            var right = engine.Resize(plan, high - (high - low) / 3);
            if (Profit(left) > Profit(best)) best = left;
            if (Profit(right) > Profit(best)) best = right;
            if (Profit(left) < Profit(right)) low = left.Legs[0].AmountIn;
            else high = right.Legs[0].AmountIn;
        }

        return best;
    }

    private async Task<ExecutionResult> TryExecuteAsync(
        AppSettings cfg, ChainToken wax, IReadOnlyList<Opportunity> opportunities, bool executing, CancellationToken ct)
    {
        if (!executing) return new ExecutionResult(false, "Automatic execution is disabled.");
        if (opportunities.Count == 0) return new ExecutionResult(false, "No round trip passed the simulation.");

        var preflight = await execution.GetExecutorPreflightAsync(forceRefresh: false, ct);
        state.MarkExecutorPreflight(preflight);
        if (!preflight.Ready) return new ExecutionResult(false, $"Executor is not ready ({preflight.Stage}): {preflight.Error}");

        var cooldown = TimeSpan.FromMinutes(Math.Clamp(cfg.ArbitrageExecutionCooldownMinutes, 1, 1_440));
        foreach (var opportunity in opportunities)
        {
            var leg = opportunity.Plan.Legs[0];
            var lockKey = $"arbitrage:execution:{Hash(leg.Path.Key)}";
            if (!await cache.StringSetAsync(lockKey, "1", cooldown, When.NotExists)) continue;

            var description = $"{wax.FormatAsset(leg.AmountIn)} via {Describe(leg.Path)}";
            try
            {
                var transaction = await execution.TransferAsync(
                    wax, leg.AmountIn, leg.Contract, engine.BuildMemo(leg, wax, opportunity.MinimumReturn, cfg.ArbitrageAccount), ct);
                log.LogWarning("Executed arbitrage {Transaction}: {Description}, at least {Minimum} back", transaction, description, wax.FormatAsset(opportunity.MinimumReturn));
                return new ExecutionResult(true, $"Executed {description}: `{transaction}`, at least {wax.FormatAsset(opportunity.MinimumReturn)} back.");
            }
            catch (ArbitrageRejectedException ex)
            {
                // Nothing left the account: somebody else took the price difference first. The next one may still work.
                log.LogInformation("Opportunity gone before execution: {Description}: {Reason}", description, ex.Message);
                await cache.KeyDeleteAsync(lockKey);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The outcome may be unknown, so the lock stays and nothing else is sent in this scan.
                log.LogError(ex, "Arbitrage execution failed: {Description}", description);
                return new ExecutionResult(false, $"Execution failed for {description}: {ex.Message}");
            }
        }

        return new ExecutionResult(false, "The confirmed round trips are in cooldown or were taken before execution.");
    }

    /// <summary>Measures how often routes across exchanges beat Alcor alone, on a rotating sample of tokens.</summary>
    private async Task CompareWithAlcorAsync(AppSettings cfg, ChainToken wax, ScanStats stats, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var catalog = await scope.ServiceProvider.GetRequiredService<TokenCatalogService>()
            .GetTokensAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), ct);
        var tokens = catalog.Where(token => token.Id != WaxId && engine.FindToken(token.Id) is not null)
            .Take(cfg.ArbitrageMaxTokensPerScan > 0 ? cfg.ArbitrageMaxTokensPerScan : 150)
            .ToArray();
        if (tokens.Length == 0) return;

        for (var i = 0; i < Math.Min(ComparisonsPerScan, tokens.Length); i++)
        {
            var token = tokens[comparisonOffset++ % tokens.Length];
            stats.Lookups++;
            var quote = await engine.CompareAsync(WaxId, token.Id, ToRaw(ComparisonWax), cfg.ArbitrageMaxHops, verify: false, ct);
            var neo = Math.Max(quote.Neo?.NetOut ?? 0, quote.Split?.NetOut ?? 0);
            if (quote.Alcor is null || neo == 0) continue;

            stats.Compared++;
            var improvement = ((decimal)neo / quote.Alcor.NetOut - 1) * 100;
            if (improvement <= 0) continue;
            stats.NeoBetter++;
            if (improvement > stats.BestImprovement)
            {
                stats.BestImprovement = Math.Round(improvement, 4);
                stats.BestComparison = $"{wax.FormatAsset(ToRaw(ComparisonWax))} to {token.Symbol} (simulation not run)";
            }

            if (cfg.ArbitrageRequestDelayMilliseconds > 0)
                await Task.Delay(Math.Min(cfg.ArbitrageRequestDelayMilliseconds, 5_000), ct);
        }
    }

    private async Task PostOpportunitiesAsync(
        AppSettings cfg, ChainToken wax, IReadOnlyList<Opportunity> opportunities, ExecutionResult result, CancellationToken ct)
    {
        var signature = string.Join('|', opportunities.Select(x => x.Plan.Legs[0].Path.Key)) + result.Executed;
        var cooldown = TimeSpan.FromMinutes(Math.Clamp(cfg.ArbitrageAlertCooldownMinutes, 1, 1_440));
        if (!result.Executed && !await cache.StringSetAsync($"arbitrage:discord:opportunity:{Hash(signature)}", "1", cooldown, When.NotExists)) return;

        var lines = new List<string> { "**NeoOnEdge arbitrage monitor**", result.Summary, "" };
        lines.AddRange(opportunities.Select((x, i) =>
            $"#{i + 1} {wax.FormatAsset(x.Plan.Legs[0].AmountIn)} → {wax.FormatAsset(x.Received)} (+{wax.FormatAsset(x.Profit)}) via {Describe(x.Plan.Legs[0].Path)}"));
        await SendDiscordAsync(string.Join('\n', lines), ct);
    }

    private async Task PostHeartbeatAsync(AppSettings cfg, bool executing, ScanStats stats, CancellationToken ct)
    {
        var minutes = Math.Clamp(cfg.ArbitrageNoOpportunityHeartbeatMinutes, 0, 10_080);
        if (minutes == 0 || !await cache.StringSetAsync("arbitrage:discord:no-opportunity-heartbeat", "1", TimeSpan.FromMinutes(minutes), When.NotExists)) return;
        await SendDiscordAsync(
            "**NeoOnEdge arbitrage monitor**\n" +
            $"No profitable round trip right now ({stats.Candidates} candidates, {stats.Rejected} failed simulation). " +
            $"Automatic execution is {(executing ? "enabled" : "disabled")}.", ct);
    }

    private async Task SendDiscordAsync(string content, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.Value.ArbitrageDiscordWebhookUrl)) return;
        if (content.Length > 1_900) content = content[..1_850] + "\n…truncated";
        try
        {
            using var http = httpFactory.CreateClient();
            using var response = await http.PostAsJsonAsync(
                settings.Value.ArbitrageDiscordWebhookUrl, new { username = "NeoOnEdge Arbitrage Monitor", content }, ct);
            if (!response.IsSuccessStatusCode) log.LogWarning("Discord webhook returned HTTP {StatusCode}", (int)response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            log.LogWarning(ex, "Discord webhook could not be reached");
        }
    }

    private static long[] ProbeAmounts(AppSettings cfg, long maxRaw)
        => cfg.ArbitrageProbeWaxAmounts
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => decimal.TryParse(x, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) ? ToRaw(amount) : 0)
            .Where(x => x > 0 && x < maxRaw)
            .Append(maxRaw)
            .Distinct()
            .Order()
            .ToArray();

    private static long Profit(RoutePlan plan) => plan.NetOut - plan.Legs[0].AmountIn;

    private static long RequiredProfit(AppSettings cfg, long amount)
        => Math.Max(1, Math.Max(ToRaw(cfg.ArbitrageMinProfitWax), (long)(amount * cfg.ArbitrageMinProfitPercent / 100m)));

    private static long ToRaw(decimal wax) => (long)Math.Floor(Math.Clamp(wax, 0, 1_000_000_000m) * 100_000_000m);

    private static string Describe(RoutePath path)
        => path.Hops[0].From.Symbol + string.Concat(path.Hops.Select(hop => $" → {hop.To.Symbol} ({NeoRouteQuoteService.SourceLabel(hop.Pool.Src)} {hop.Pool.PairId})"));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();

    private sealed record Opportunity(RoutePlan Plan, long MinimumReturn, long Received)
    {
        public long Profit => Received - Plan.Legs[0].AmountIn;
    }

    private sealed record ExecutionResult(bool Executed, string Summary);

    private sealed class ScanStats
    {
        public int Candidates, Lookups, Rejected, Compared, NeoBetter;
        public decimal BestImprovement;
        public string? BestComparison;
    }
}
