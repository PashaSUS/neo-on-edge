using System.Globalization;
using System.Numerics;

namespace NeoOnEdge.Api.Services.Routing;

/// <summary>A token exactly as the chain describes it. Precision comes from the pool rows, never from a guess.</summary>
public sealed record ChainToken(string Id, string Symbol, string Contract, int Precision)
{
    public static ChainToken Create(string symbol, string contract, int precision)
        => new($"{symbol.ToLowerInvariant()}-{contract}", symbol, contract, precision);

    public string Format(long raw)
    {
        var digits = raw.ToString(CultureInfo.InvariantCulture);
        if (Precision == 0) return digits;
        digits = digits.PadLeft(Precision + 1, '0');
        return $"{digits[..^Precision]}.{digits[^Precision..]}";
    }

    public string FormatAsset(long raw) => $"{Format(raw)} {Symbol}";
}

/// <summary>Immutable state of one pool. All amounts are raw integers, as in the contracts.</summary>
public abstract record LiquidityPool(string Src, string PairId, ChainToken TokenA, ChainToken TokenB)
{
    public string Key => $"{Src}:{PairId}";
    public abstract decimal FeeBps { get; }
    public abstract long BalanceA { get; }
    public abstract long BalanceB { get; }

    /// <summary>False when the quote ignores liquidity changes further along the curve, so it may be too high.</summary>
    public virtual bool IsExact => true;

    /// <summary>Output for an exact input, or 0 when the pool cannot fill it.</summary>
    public abstract long Quote(bool aToB, long amountIn);

    /// <summary>Raw output per raw input for an infinitely small trade, after the pool fee.</summary>
    public abstract double SpotRate(bool aToB);
}

/// <summary>x*y=k pool: Defibox (d), Taco (t) and NeftyBlocks (n). All three keep 0.3% of the input.</summary>
public sealed record ConstantProductPool(
    string Src, string PairId, ChainToken TokenA, ChainToken TokenB, long ReserveA, long ReserveB)
    : LiquidityPool(Src, PairId, TokenA, TokenB)
{
    private const long FeePerMille = 3;

    public override decimal FeeBps => 30m;
    public override long BalanceA => ReserveA;
    public override long BalanceB => ReserveB;

    public override long Quote(bool aToB, long amountIn)
    {
        var (reserveIn, reserveOut) = aToB ? (ReserveA, ReserveB) : (ReserveB, ReserveA);
        if (amountIn <= 0 || reserveIn <= 0 || reserveOut <= 0) return 0;

        // The contracts take trade and protocol fees separately and round each one up.
        var tradeFee = CeilDiv(amountIn, 2, 1000);
        var protocolFee = CeilDiv(amountIn, FeePerMille - 2, 1000);
        var afterFee = amountIn - tradeFee - protocolFee;
        if (afterFee <= 0) return 0;

        return (long)((UInt128)reserveOut * (ulong)afterFee / ((UInt128)reserveIn + (ulong)afterFee));
    }

    public override double SpotRate(bool aToB)
        => (aToB ? (double)ReserveB / ReserveA : (double)ReserveA / ReserveB) * 0.997;

    private static long CeilDiv(long value, long numerator, long denominator)
        => (long)(((Int128)value * numerator + denominator - 1) / denominator);
}

public readonly record struct PoolTick(int Id, BigInteger LiquidityNet, BigInteger SqrtPriceX64);

/// <summary>
/// Alcor swap.alcor pool (a2): concentrated liquidity with X64 square-root prices.
/// Without <see cref="Ticks"/> the current liquidity is assumed to hold everywhere, which is only good enough
/// for ranking; the quote service loads the ticks of every pool it is about to use.
/// </summary>
public sealed record AlcorPool(
    string PairId, ChainToken TokenA, ChainToken TokenB, long QuantityA, long QuantityB,
    int FeePips, BigInteger SqrtPriceX64, int Tick, BigInteger Liquidity)
    : LiquidityPool("a2", PairId, TokenA, TokenB)
{
    private const int FeeDenominator = 1_000_000;

    /// <summary>Initialised ticks in ascending order, or null when they have not been loaded.</summary>
    public PoolTick[]? Ticks { get; init; }
    public DateTimeOffset TicksLoadedAt { get; init; }

    public override decimal FeeBps => FeePips / 100m;
    public override long BalanceA => QuantityA;
    public override long BalanceB => QuantityB;
    public override bool IsExact => Ticks is not null;

    public override double SpotRate(bool aToB)
    {
        var sqrt = (double)SqrtPriceX64 / 18446744073709551616d;
        var price = sqrt * sqrt;
        return (aToB ? price : 1 / price) * (1 - FeePips / (double)FeeDenominator);
    }

    public override long Quote(bool aToB, long amountIn)
    {
        if (amountIn <= 0 || SqrtPriceX64.IsZero) return 0;

        var available = aToB ? QuantityB : QuantityA;
        BigInteger remaining = amountIn, output = BigInteger.Zero, sqrtPrice = SqrtPriceX64, liquidity = Liquidity;
        var ticks = Ticks;
        var next = ticks is null ? -1 : NextTickIndex(ticks, aToB);

        while (remaining.Sign > 0)
        {
            BigInteger? target = null;
            if (ticks is not null)
            {
                if (next < 0 || next >= ticks.Length) return 0; // ran out of liquidity
                target = ticks[next].SqrtPriceX64;
            }

            if (liquidity.Sign > 0)
            {
                var afterFee = remaining * (FeeDenominator - FeePips) / FeeDenominator;
                var toTarget = target is null
                    ? (BigInteger?)null
                    : aToB
                        ? AmountA(target.Value, sqrtPrice, liquidity, roundUp: true)
                        : AmountB(sqrtPrice, target.Value, liquidity, roundUp: true);
                var reachesTarget = toTarget is not null && afterFee >= toTarget.Value;
                var end = reachesTarget ? target!.Value : NextSqrtPrice(aToB, sqrtPrice, liquidity, afterFee);

                output += aToB
                    ? AmountB(end, sqrtPrice, liquidity, roundUp: false)
                    : AmountA(sqrtPrice, end, liquidity, roundUp: false);
                sqrtPrice = end;

                if (!reachesTarget) break;
                remaining -= toTarget!.Value + CeilDiv(toTarget.Value * FeePips, FeeDenominator - FeePips);
            }
            else if (target is null)
            {
                return 0;
            }
            else
            {
                sqrtPrice = target.Value;
            }

            liquidity += aToB ? -ticks![next].LiquidityNet : ticks![next].LiquidityNet;
            next += aToB ? -1 : 1;
        }

        return output > available ? 0 : (long)output;
    }

    /// <summary>Largest tick at or below the current one when the price falls, smallest tick above it when it rises.</summary>
    private int NextTickIndex(PoolTick[] ticks, bool aToB)
    {
        int low = 0, high = ticks.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (ticks[middle].Id <= Tick) low = middle + 1;
            else high = middle;
        }

        return aToB ? low - 1 : low;
    }

    private static BigInteger AmountA(BigInteger lower, BigInteger upper, BigInteger liquidity, bool roundUp)
    {
        var numerator = (liquidity << 64) * (upper - lower);
        return roundUp
            ? CeilDiv(CeilDiv(numerator, upper), lower)
            : numerator / upper / lower;
    }

    private static BigInteger AmountB(BigInteger lower, BigInteger upper, BigInteger liquidity, bool roundUp)
    {
        var product = liquidity * (upper - lower);
        return roundUp ? CeilDiv(product, BigInteger.One << 64) : product >> 64;
    }

    private static BigInteger NextSqrtPrice(bool aToB, BigInteger sqrtPrice, BigInteger liquidity, BigInteger amountIn)
    {
        if (!aToB) return sqrtPrice + (amountIn << 64) / liquidity;
        var scaled = liquidity << 64;
        return CeilDiv(scaled * sqrtPrice, scaled + amountIn * sqrtPrice);
    }

    private static BigInteger CeilDiv(BigInteger value, BigInteger divisor)
    {
        var quotient = BigInteger.DivRem(value, divisor, out var remainder);
        return remainder.IsZero ? quotient : quotient + 1;
    }
}

public static class TickMath
{
    private static readonly BigInteger[] Factors =
    [
        .. new[]
        {
            "fffcb933bd6fad37aa2d162d1a594001", "fff97272373d413259a46990580e213a", "fff2e50f5f656932ef12357cf3c7fdcc",
            "ffe5caca7e10e4e61c3624eaa0941cd0", "ffcb9843d60f6159c9db58835c926644", "ff973b41fa98c081472e6896dfb254c0",
            "ff2ea16466c96a3843ec78b326b52861", "fe5dee046a99a2a811c461f1969c3053", "fcbe86c7900a88aedcffc83b479aa3a4",
            "f987a7253ac413176f2b074cf7815e54", "f3392b0822b70005940c7a398e4b70f3", "e7159475a2c29b7443b29c7fa6e889d9",
            "d097f3bdfd2022b8845ad8f792aa5825", "a9f746462d870fdf8a65dc1f90e061e5", "70d869a156d2a1b890bb3df62baf32f7",
            "31be135f97d08fd981231505542fcfa6", "9aa508b5b7a84e1c677de54f3e99bc9", "5d6af8dedb81196699c329225ee604",
            "2216e584f5fa1ea926041bedfe98", "48a170391f7dc42444e8fa2"
        }.Select(hex => BigInteger.Parse("0" + hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture))
    ];

    /// <summary>sqrt(1.0001^tick) * 2^64, rounded up.</summary>
    public static BigInteger SqrtPriceAtTick(int tick)
    {
        var magnitude = Math.Abs(tick);
        var ratio = BigInteger.One << 128;
        for (var bit = 0; bit < Factors.Length; bit++)
            if ((magnitude & (1 << bit)) != 0)
                ratio = ratio * Factors[bit] >> 128;

        if (tick > 0) ratio = ((BigInteger.One << 256) - 1) / ratio;
        return (ratio + (BigInteger.One << 64) - 1) >> 64;
    }
}
