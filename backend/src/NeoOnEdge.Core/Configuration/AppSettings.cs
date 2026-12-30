namespace NeoOnEdge.Core.Configuration;

public class AppSettings
{
    public string PostgresConnectionString { get; set; } = default!;
    public string RedisConnectionString { get; set; } = default!;
    public string WaxShipEndpoint { get; set; } = "";
    public string WaxShipEndpoints { get; set; } = "wss://wax.eosphere.io/ship,wss://wax.eu.eosamsterdam.net/ship,wss://api.waxsweden.org/ship";
    public string HyperionEndpoint { get; set; } = "https://wax.eosusa.io";
    public bool ShipEnabled { get; set; } = true;
    public bool HyperionFallbackEnabled { get; set; } = true;
    public int HyperionFallbackIntervalSeconds { get; set; } = 60;
    public int HyperionInitialLookbackHours { get; set; } = 168;
    public int HyperionRequestTimeoutSeconds { get; set; } = 20;
    public int ShipReconnectDelaySeconds { get; set; } = 5;
    public long StartBlock { get; set; } = 0;
    public bool ReplayEnabled { get; set; } = true;
    public string ContractAccount { get; set; } = "swap.neo";
    public int NeoRouteFeeBps { get; set; } = 50;
    public string AdminSecret { get; set; } = default!;
    public string AllowedOrigins { get; set; } = "*";
    public string AlcorEndpoint { get; set; } = "https://wax.alcor.exchange";
    public string WaxRpcEndpoint { get; set; } = "https://wax.greymass.com";
    // Extra RPC endpoints, comma-separated, used when WaxRpcEndpoint is down or rate-limiting
    public string WaxRpcEndpoints { get; set; } = "https://api.waxsweden.org,https://wax.api.eosnation.io,https://wax.eosphere.io";
    // Full refresh of the on-chain pool tables; the pools used by a quote are re-read on demand
    public int ChainPoolRefreshSeconds { get; set; } = 60;
    // Existing account that acts as the trader in route simulations. It never signs anything.
    public string RouteSimulationAccount { get; set; } = "arb.neo";
    public string WaxLightApiEndpoint { get; set; } = "https://wax.light-api.net";
    public int DataRetentionDays { get; set; } = 30;
    public int DataRetentionCleanupIntervalHours { get; set; } = 6;
    public bool ArbitrageScannerEnabled { get; set; } = false;
    public string ArbitrageDiscordWebhookUrl { get; set; } = "";
    public int ArbitrageScanIntervalSeconds { get; set; } = 300;
    public decimal ArbitrageMaxInputWax { get; set; } = 100m;
    public string ArbitrageProbeWaxAmounts { get; set; } = "5,10,25,50,100";
    public int ArbitrageMaxHops { get; set; } = 4;
    public int ArbitrageMaxTokensPerScan { get; set; } = 150;
    public decimal ArbitrageMinProfitPercent { get; set; } = 0.10m;
    public decimal ArbitrageMinProfitWax { get; set; } = 0.01m;
    public int ArbitrageAlertTopCount { get; set; } = 10;
    public int ArbitrageAlertCooldownMinutes { get; set; } = 30;
    public int ArbitrageNoOpportunityHeartbeatMinutes { get; set; } = 60;
    public int ArbitrageRequestDelayMilliseconds { get; set; } = 100;
    public bool ArbitrageExecutionEnabled { get; set; } = false;
    public string ArbitrageAccount { get; set; } = "";
    public string ArbitrageExecutorUrl { get; set; } = "http://localhost:8787";
    public string ArbitrageExecutorSecret { get; set; } = "";
    public decimal ArbitrageMaxExecutionWax { get; set; } = 5m;
    public int ArbitrageExecutionCooldownMinutes { get; set; } = 30;
    // Seq logging
    public bool SeqEnabled { get; set; } = false;
    public string SeqUrl { get; set; } = "";
    public string SeqApiKey { get; set; } = "";
    // Neo route / safety caps (tunable)
    public int NeoRouteMaxHops { get; set; } = 4;
}
