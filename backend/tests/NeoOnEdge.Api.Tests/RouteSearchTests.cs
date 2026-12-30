using System.Text.Json;
using NeoOnEdge.Api.Services.Routing;
using Xunit;

namespace NeoOnEdge.Api.Tests;

public sealed class RouteSearchTests
{
    private static readonly ChainToken Wax = ChainToken.Create("WAX", "eosio.token", 8);
    private static readonly ChainToken Usdt = ChainToken.Create("USDT", "usdt.alcor", 4);
    private static readonly ChainToken Tlm = ChainToken.Create("TLM", "alien.worlds", 4);
    private static readonly ChainToken FakeUsdt = ChainToken.Create("USDT", "scamcontract", 4);
    private const long Unit = 100_000_000;

    [Fact]
    public void Finds_the_two_hop_route_when_it_pays_more()
    {
        var graph = Graph(
            Pool("d", "1", Wax, Usdt, 1_000 * Unit, 1_000_000),
            Pool("t", "2", Wax, Tlm, 100_000 * Unit, 100_000_0000),
            Pool("n", "3", Tlm, Usdt, 100_000_0000, 200_000_0000));

        var best = Find(graph, Wax, Usdt, 10 * Unit)[0];

        Assert.Equal("t:2-n:3", best.Key);
        Assert.Equal(best.GrossOut, best.Simulate(10 * Unit));
    }

    [Fact]
    public void A_huge_supply_token_does_not_hide_the_good_pool()
    {
        var pools = Enumerable.Range(0, 200)
            .Select(i => Pool("t", $"JUNK{i}", Wax, ChainToken.Create("JUNK", $"junk{i}", 0), Unit, long.MaxValue / 4))
            .Append(Pool("t", "GOOD", Wax, Tlm, 1_000 * Unit, 4_000_0000))
            .Append(Pool("d", "9", Tlm, Usdt, 4_000_0000, 50_0000)).ToArray();

        Assert.Equal("t:GOOD-d:9", Find(Graph(pools), Wax, Usdt, Unit)[0].Key);
    }

    [Fact]
    public void Tokens_with_the_same_symbol_on_other_contracts_are_not_mixed_up()
    {
        var graph = Graph(Pool("d", "1", Wax, FakeUsdt, 100 * Unit, 1_000_000_0000));
        Assert.Empty(Find(graph, Wax, Usdt, Unit));
    }

    [Fact]
    public void Round_trips_never_reuse_a_pool()
    {
        var graph = Graph(
            Pool("d", "1", Wax, Tlm, 1_000 * Unit, 4_000_0000),
            Pool("t", "2", Wax, Tlm, 1_000 * Unit, 5_000_0000));

        var cycles = Find(graph, Wax, Wax, Unit);

        Assert.Equal("t:2-d:1", cycles[0].Key);
        Assert.True(cycles[0].GrossOut > Unit);
        Assert.DoesNotContain(cycles, x => x.Hops[0].Slot == x.Hops[^1].Slot);
    }

    [Fact]
    public void Blocked_pools_are_left_out()
    {
        var graph = Graph(
            Pool("d", "1", Wax, Usdt, 1_000 * Unit, 100_0000),
            Pool("t", "2", Wax, Usdt, 1_000 * Unit, 90_0000));
        var paths = RouteSearch.Find(graph, Wax.Id, Usdt.Id, Unit, 2, 10, pool => pool.Key != "d:1");
        Assert.Equal("t:2", Assert.Single(paths).Key);
    }

    [Fact]
    public void Split_uses_both_pools_and_spends_exactly_the_input()
    {
        var graph = Graph(
            Pool("d", "1", Wax, Usdt, 1_000 * Unit, 100_0000),
            Pool("t", "2", Wax, Usdt, 1_000 * Unit, 100_0000));
        const long amount = 200 * Unit + 7;
        var paths = Find(graph, Wax, Usdt, amount);

        var legs = RouteSplitter.Split(paths, amount, (_, gross) => gross)!;

        Assert.Equal(2, legs.Count);
        Assert.Equal(amount, legs.Sum(x => x.AmountIn));
        Assert.True(legs.Sum(x => x.NetOut) > paths[0].GrossOut);
        Assert.All(legs, leg => Assert.InRange(leg.AmountIn, amount * 45 / 100, amount * 55 / 100));
    }

    [Fact]
    public void A_deep_pool_is_not_split_with_a_poor_one()
    {
        var graph = Graph(
            Pool("d", "1", Wax, Usdt, 1_000_000 * Unit, 100_000_0000),
            Pool("t", "2", Wax, Usdt, 1_000 * Unit, 50_0000));
        Assert.Null(RouteSplitter.Split(Find(graph, Wax, Usdt, Unit), Unit, (_, gross) => gross));
    }

    [Theory]
    [InlineData("""{"error":{"code":3050003,"what":"eosio_assert_message","details":[{"message":"slippage: below minimum"}]}}""", VerificationStatus.Rejected)]
    [InlineData("""{"processed":{"except":{"code":3050003,"message":"assertion failure","stack":[{"data":{"s":"overdrawn balance"}}]}}}""", VerificationStatus.Rejected)]
    [InlineData("""{"processed":{"except":{"code":3080004,"message":"CPU usage","stack":[]}}}""", VerificationStatus.Unavailable)]
    public void Chain_failures_are_told_apart_from_resource_limits(string response, VerificationStatus expected)
        => Assert.Equal(expected, RouteVerifier.Read(JsonSerializer.Deserialize<JsonElement>(response), "me", Usdt, new HashSet<string> { "swap.neo" }).Status);

    [Fact]
    public void Verification_counts_only_the_payout_from_the_router()
    {
        const string response = """
            {"processed":{"except":null,"action_traces":[
              {"receiver":"usdt.alcor","act":{"account":"usdt.alcor","name":"transfer","data":{"from":"swap.alcor","to":"me","quantity":"9.0000 USDT"}}},
              {"receiver":"usdt.alcor","act":{"account":"usdt.alcor","name":"transfer","data":{"from":"swap.neo","to":"me","quantity":"1.2345 USDT"}}},
              {"receiver":"me","act":{"account":"usdt.alcor","name":"transfer","data":{"from":"swap.neo","to":"me","quantity":"1.2345 USDT"}}}]}}
            """;
        var result = RouteVerifier.Read(JsonSerializer.Deserialize<JsonElement>(response), "me", Usdt, new HashSet<string> { "swap.neo" });
        Assert.Equal((VerificationStatus.Confirmed, 12_345L), (result.Status, result.Received));
    }

    private static IReadOnlyList<RoutePath> Find(PoolGraph graph, ChainToken from, ChainToken to, long amount)
        => RouteSearch.Find(graph, from.Id, to.Id, amount, 3, 20, _ => true);

    private static ConstantProductPool Pool(string src, string id, ChainToken a, ChainToken b, long reserveA, long reserveB)
        => new(src, id, a, b, reserveA, reserveB);

    private static PoolGraph Graph(params LiquidityPool[] pools)
        => new(pools.ToDictionary(x => x.Key, x => new PoolSlot(x)));
}
