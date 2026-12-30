using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NeoOnEdge.Core.Configuration;

namespace NeoOnEdge.Api.Services.Routing;

public enum VerificationStatus { Confirmed, Rejected, Unavailable }

/// <param name="Received">Raw output the receiving account got in the simulated transaction.</param>
public sealed record Verification(VerificationStatus Status, long Received, string? Reason);

public sealed record TokenTransfer(string From, string Contract, string To, string Quantity, string Memo);

/// <summary>
/// Runs a route on a real node with compute_transaction: the contracts execute, nothing is signed or broadcast.
/// This catches what pool numbers cannot show, such as transfer taxes, frozen tokens and closed pools.
/// </summary>
public sealed class RouteVerifier(WaxRpc rpc, ChainPoolSource pools, IOptions<AppSettings> settings)
{
    // Error codes about the simulated account's CPU, RAM or the expiry say nothing about the route.
    private static readonly HashSet<long> InconclusiveCodes = [3040005, 3080001, 3080002, 3080004, 3080005, 3080006, 3081001];
    private static readonly string[] Funders = ["swap.alcor", "swap.taco"];

    private volatile ChainInfo? chainInfo;
    private sealed record ChainInfo(JsonElement Value, DateTimeOffset ReadAt);

    /// <param name="payer">Account that really holds the input, or null to lend it from a DEX inside the simulation.</param>
    public async Task<Verification> VerifyAsync(
        ChainToken input, ChainToken output, IReadOnlyList<(string Contract, long Amount, string Memo)> legs,
        string? payer, CancellationToken ct)
    {
        var trader = payer ?? settings.Value.RouteSimulationAccount;
        var transfers = legs.Select(leg => new TokenTransfer(trader, input.Contract, leg.Contract, input.FormatAsset(leg.Amount), leg.Memo)).ToList();
        if (payer is null)
        {
            var funder = FindFunder(input, legs.Sum(leg => leg.Amount));
            if (funder is null) return new Verification(VerificationStatus.Unavailable, 0, $"No account can lend {input.Symbol} for a simulation.");
            transfers.Insert(0, new TokenTransfer(funder, input.Contract, trader, input.FormatAsset(legs.Sum(leg => leg.Amount)), "route simulation"));
        }

        try
        {
            var info = await GetChainInfoAsync(ct);
            var result = await rpc.PostAsync(
                "/v1/chain/compute_transaction",
                new
                {
                    transaction = new
                    {
                        signatures = Array.Empty<string>(), compression = 0, packed_context_free_data = "",
                        packed_trx = TransactionPacker.Pack(transfers, info)
                    }
                }, ct);
            return Read(result, trader, output, legs.Select(leg => leg.Contract).ToHashSet(StringComparer.Ordinal));
        }
        catch (WaxRpcException ex)
        {
            return new Verification(VerificationStatus.Unavailable, 0, ex.Message);
        }
    }

    /// <summary>The info only anchors the transaction to a recent block, so one read serves several simulations.</summary>
    private async Task<JsonElement> GetChainInfoAsync(CancellationToken ct)
    {
        var known = chainInfo;
        if (known is not null && DateTimeOffset.UtcNow - known.ReadAt < TimeSpan.FromSeconds(15)) return known.Value;
        var value = await rpc.PostAsync("/v1/chain/get_info", new { }, ct);
        chainInfo = new ChainInfo(value, DateTimeOffset.UtcNow);
        return value;
    }

    private string? FindFunder(ChainToken token, long amount)
        => Funders.FirstOrDefault(account =>
        {
            Int128 held = 0;
            var src = account == "swap.alcor" ? "a2" : "t";
            foreach (var hop in pools.Graph.From(token.Id))
                if (hop.Pool.Src == src) held += hop.AToB ? hop.Pool.BalanceA : hop.Pool.BalanceB;
            return held >= amount;
        });

    internal static Verification Read(JsonElement result, string trader, ChainToken output, IReadOnlySet<string> payers)
    {
        if (result.TryGetProperty("error", out var error))
            return Failed(error.TryGetProperty("code", out var c) ? c.GetInt64() : 0, WaxRpc.Describe(result));

        if (!result.TryGetProperty("processed", out var processed))
            return new Verification(VerificationStatus.Unavailable, 0, "The node returned no trace.");

        if (processed.TryGetProperty("except", out var except) && except.ValueKind == JsonValueKind.Object)
        {
            var reason = except.TryGetProperty("message", out var message) ? message.GetString() : null;
            if (except.TryGetProperty("stack", out var stack) && stack.ValueKind == JsonValueKind.Array)
                foreach (var frame in stack.EnumerateArray())
                    if (frame.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                        data.TryGetProperty("s", out var text)) { reason = text.GetString(); break; }
            return Failed(except.TryGetProperty("code", out var code) ? code.GetInt64() : 0, reason ?? "The chain rejected the route.");
        }

        long received = 0;
        foreach (var trace in processed.GetProperty("action_traces").EnumerateArray()) Collect(trace);
        return new Verification(VerificationStatus.Confirmed, received, null);

        void Collect(JsonElement trace)
        {
            var act = trace.GetProperty("act");
            if (act.GetProperty("name").GetString() == "transfer" &&
                act.GetProperty("account").GetString() == output.Contract &&
                trace.GetProperty("receiver").GetString() == output.Contract &&
                act.GetProperty("data") is { ValueKind: JsonValueKind.Object } data &&
                data.GetProperty("to").GetString() == trader &&
                payers.Contains(data.GetProperty("from").GetString() ?? ""))
            {
                var (token, raw) = ChainPoolSource.ReadAsset(data.GetProperty("quantity").GetString()!, output.Contract);
                if (token.Id == output.Id) received += raw;
            }

            if (trace.TryGetProperty("inline_traces", out var inline) && inline.ValueKind == JsonValueKind.Array)
                foreach (var child in inline.EnumerateArray()) Collect(child);
        }

        static Verification Failed(long code, string reason)
            => new(InconclusiveCodes.Contains(code) ? VerificationStatus.Unavailable : VerificationStatus.Rejected, 0, reason);
    }
}

/// <summary>Minimal Antelope serialiser for a transaction made only of token transfers.</summary>
internal static class TransactionPacker
{
    public static string Pack(IReadOnlyList<TokenTransfer> transfers, JsonElement chainInfo)
    {
        var head = DateTime.SpecifyKind(
            DateTime.Parse(chainInfo.GetProperty("head_block_time").GetString()!, CultureInfo.InvariantCulture), DateTimeKind.Utc);
        var libId = Convert.FromHexString(chainInfo.GetProperty("last_irreversible_block_id").GetString()!);

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((uint)new DateTimeOffset(head).ToUnixTimeSeconds() + 120);
        writer.Write((ushort)(chainInfo.GetProperty("last_irreversible_block_num").GetUInt32() & 0xffff));
        writer.Write(BinaryPrimitives.ReadUInt32LittleEndian(libId.AsSpan(8, 4)));
        writer.Write((byte)0); // max_net_usage_words
        writer.Write((byte)0); // max_cpu_usage_ms
        writer.Write((byte)0); // delay_sec
        writer.Write((byte)0); // context-free actions
        writer.Write7BitEncodedInt(transfers.Count);
        foreach (var transfer in transfers)
        {
            writer.Write(Name(transfer.Contract));
            writer.Write(Name("transfer"));
            writer.Write((byte)1);
            writer.Write(Name(transfer.From));
            writer.Write(Name("active"));

            var memo = Encoding.UTF8.GetBytes(transfer.Memo);
            using var data = new MemoryStream();
            using var body = new BinaryWriter(data);
            body.Write(Name(transfer.From));
            body.Write(Name(transfer.To));
            WriteAsset(body, transfer.Quantity);
            body.Write7BitEncodedInt(memo.Length);
            body.Write(memo);
            body.Flush();
            writer.Write7BitEncodedInt((int)data.Length);
            writer.Write(data.ToArray());
        }

        writer.Write((byte)0); // extensions
        writer.Flush();
        return Convert.ToHexString(stream.ToArray()).ToLowerInvariant();
    }

    internal static ulong Name(string value)
    {
        ulong result = 0;
        for (var i = 0; i < 13; i++)
        {
            var c = i < value.Length ? value[i] : '.';
            ulong symbol = c switch
            {
                >= 'a' and <= 'z' => (ulong)(c - 'a' + 6),
                >= '1' and <= '5' => (ulong)(c - '0'),
                _ => 0
            };
            result |= i < 12 ? (symbol & 31) << (59 - 5 * i) : symbol & 15;
        }

        return result;
    }

    private static void WriteAsset(BinaryWriter writer, string quantity)
    {
        var (token, raw) = ChainPoolSource.ReadAsset(quantity, "");
        Span<byte> code = stackalloc byte[7];
        code.Clear();
        Encoding.ASCII.GetBytes(token.Symbol, code);
        writer.Write(raw);
        writer.Write((byte)token.Precision);
        writer.Write(code);
    }
}
