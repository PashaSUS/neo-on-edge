using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NeoOnEdge.Core.Configuration;

namespace NeoOnEdge.Api.Services.Routing;

public sealed class WaxRpcException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Read-only chain calls with failover. An endpoint that rate-limits or times out is rested for a while.</summary>
public sealed class WaxRpc(IHttpClientFactory httpFactory, IOptions<AppSettings> settings, ILogger<WaxRpc> log)
{
    private static readonly TimeSpan Rest = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim gate = new(20, 20);
    private readonly ConcurrentDictionary<string, DateTimeOffset> resting = new();
    private readonly string[] endpoints = new[] { settings.Value.WaxRpcEndpoint }
        .Concat(settings.Value.WaxRpcEndpoints.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .Where(x => !string.IsNullOrWhiteSpace(x))
        .Select(x => x.TrimEnd('/'))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    /// <summary>
    /// Returns the response body. nodeos reports a rejected transaction as HTTP 500 with an "error" object;
    /// that is an answer, not an outage, so it is returned instead of being retried elsewhere.
    /// </summary>
    public async Task<JsonElement> PostAsync(string path, object body, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            Exception? last = null;
            var now = DateTimeOffset.UtcNow;
            foreach (var endpoint in endpoints.OrderBy(x => resting.TryGetValue(x, out var until) && until > now))
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    using var http = httpFactory.CreateClient("wax-rpc");
                    using var response = await http.PostAsJsonAsync(endpoint + path, body, timeout.Token);
                    var text = await response.Content.ReadAsStringAsync(timeout.Token);
                    if (response.IsSuccessStatusCode) return JsonSerializer.Deserialize<JsonElement>(text);
                    if (response.StatusCode == HttpStatusCode.InternalServerError && TryReadChainError(text, out var error))
                        return error;
                    last = new WaxRpcException($"{endpoint}{path} returned HTTP {(int)response.StatusCode}");
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    last = ex;
                }

                resting[endpoint] = DateTimeOffset.UtcNow + Rest;
                log.LogDebug("WAX RPC {Endpoint}{Path} failed: {Error}", endpoint, path, last.Message);
            }

            throw new WaxRpcException($"No WAX RPC endpoint answered {path}: {last?.Message}", last);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<(JsonElement[] Rows, string? NextKey)> GetRowsAsync(
        string code, string scope, string table, string? lower, string? upper, int limit, CancellationToken ct)
    {
        var result = await PostAsync(
            "/v1/chain/get_table_rows",
            new { json = true, code, scope, table, lower_bound = lower ?? "", upper_bound = upper ?? "", limit },
            ct);
        if (!result.TryGetProperty("rows", out var rows))
            throw new WaxRpcException($"Could not read {code}/{table}: {Describe(result)}");

        var more = result.TryGetProperty("more", out var m) && m.ValueKind == JsonValueKind.True;
        return (rows.EnumerateArray().ToArray(), more ? result.GetProperty("next_key").GetString() : null);
    }

    public static string Describe(JsonElement result)
    {
        if (!result.TryGetProperty("error", out var error)) return "unexpected response";
        var details = error.TryGetProperty("details", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(x => x.TryGetProperty("message", out var m) ? m.GetString() : null).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))
            : null;
        return details ?? (error.TryGetProperty("what", out var what) ? what.GetString() : null) ?? "unknown chain error";
    }

    private static bool TryReadChainError(string text, out JsonElement error)
    {
        error = default;
        try
        {
            error = JsonSerializer.Deserialize<JsonElement>(text);
            return error.ValueKind == JsonValueKind.Object &&
                   error.TryGetProperty("error", out var inner) &&
                   inner.ValueKind == JsonValueKind.Object &&
                   inner.TryGetProperty("code", out var code) &&
                   code.TryGetInt64(out var number) && number >= 3_000_000;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
