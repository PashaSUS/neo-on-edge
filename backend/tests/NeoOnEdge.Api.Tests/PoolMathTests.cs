using System.Globalization;
using System.Numerics;
using System.Text.Json;
using NeoOnEdge.Api.Services.Routing;
using Xunit;

namespace NeoOnEdge.Api.Tests;

/// <summary>
/// The fixture holds pool rows and tick tables read from WAX mainnet, with what the real contracts paid
/// for each input in a compute_transaction run against the same state.
/// </summary>
public sealed class PoolMathTests
{
    public static TheoryData<string, string, string> ContractSwaps()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var pool in Fixture())
            foreach (var swap in pool.GetProperty("swaps").EnumerateArray())
                data.Add(PoolOf(pool).Key, swap.GetProperty("input").GetString()!, swap.GetProperty("output").GetString()!);
        return data;
    }

    [Theory]
    [MemberData(nameof(ContractSwaps))]
    public void Quote_matches_what_the_contract_paid(string poolKey, string input, string expected)
    {
        var pool = Fixture().Select(PoolOf).Single(x => x.Key == poolKey);
        var symbol = input.Split(' ')[1];
        var (_, amount) = ChainPoolSource.ReadAsset(input, "x");
        var (_, paid) = ChainPoolSource.ReadAsset(expected, "x");

        var quote = pool.Quote(pool.TokenA.Symbol == symbol, amount);

        // Never promise more than a rounding unit above the contract, and stay within a few millionths below it.
        Assert.InRange(quote, paid - Math.Max(2, paid / 200_000), paid + 1);
    }

    [Fact]
    public void Tick_prices_bracket_the_stored_pool_price()
    {
        foreach (var row in Fixture().Where(x => x.GetProperty("src").GetString() == "a2"))
        {
            var slot = row.GetProperty("row").GetProperty("currSlot");
            var tick = slot.GetProperty("tick").GetInt32();
            var price = BigInteger.Parse(slot.GetProperty("sqrtPriceX64").ToString(), CultureInfo.InvariantCulture);
            Assert.True(TickMath.SqrtPriceAtTick(tick) <= price + 1);
            Assert.True(TickMath.SqrtPriceAtTick(tick + 1) >= price);
        }

        Assert.Equal(BigInteger.One << 64, TickMath.SqrtPriceAtTick(0));
    }

    [Fact]
    public void Empty_or_exhausted_pools_quote_zero()
    {
        var a = ChainToken.Create("AAA", "a", 4);
        var b = ChainToken.Create("BBB", "b", 4);
        Assert.Equal(0, new ConstantProductPool("d", "1", a, b, 0, 0).Quote(true, 1_000));
        Assert.Equal(0, new ConstantProductPool("d", "1", a, b, 10_000, 10_000).Quote(true, 0));

        var narrow = new AlcorPool("1", a, b, 1_000_000, 1_000_000, 3000, BigInteger.One << 64, 0, 1_000_000)
        {
            Ticks = [new(-10, 1_000_000, TickMath.SqrtPriceAtTick(-10)), new(10, -1_000_000, TickMath.SqrtPriceAtTick(10))]
        };
        Assert.True(narrow.Quote(true, 100) > 0);
        Assert.Equal(0, narrow.Quote(true, 100_000)); // more than the whole range can absorb
    }

    [Theory]
    [InlineData("1.50000000 WAX", 8, 150_000_000)]
    [InlineData("0.0001 USDT", 4, 1)]
    [InlineData("7 NFT", 0, 7)]
    public void Assets_keep_the_precision_of_the_chain(string asset, int precision, long raw)
    {
        var (token, amount) = ChainPoolSource.ReadAsset(asset, "c");
        Assert.Equal(precision, token.Precision);
        Assert.Equal(raw, amount);
        Assert.Equal(asset, token.FormatAsset(amount));
    }

    private static JsonElement[] Fixture()
        => JsonSerializer.Deserialize<JsonElement[]>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "contract-swaps.json")))!;

    private static LiquidityPool PoolOf(JsonElement fixture)
    {
        var pool = ChainPoolSource.ParsePool(fixture.GetProperty("src").GetString()!, fixture.GetProperty("row"))!;
        return pool is not AlcorPool alcor ? pool : alcor with
        {
            Ticks = fixture.GetProperty("ticks").EnumerateArray()
                .Select(x => (Id: x.GetProperty("id").GetInt32(), Net: BigInteger.Parse(x.GetProperty("liquidityNet").ToString(), CultureInfo.InvariantCulture)))
                .OrderBy(x => x.Id).Select(x => new PoolTick(x.Id, x.Net, TickMath.SqrtPriceAtTick(x.Id))).ToArray()
        };
    }
}
