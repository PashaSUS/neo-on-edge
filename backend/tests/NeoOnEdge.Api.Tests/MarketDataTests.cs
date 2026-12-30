using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NeoOnEdge.Core.Data;
using NeoOnEdge.Core.Services;
using SUS.EOS.Sharp.Services;
using Xunit;

namespace NeoOnEdge.Api.Tests;

public sealed class MarketDataTests
{
    [Fact]
    public void Both_directions_of_a_pair_become_one_row()
    {
        var market = Assert.Single(MarketSummary.Merge(
        [
            new("d", "5", "WAX", "TLM", 100, 420, 2, 10),
            new("d", "5", "TLM", "WAX", 840, 200, 3, 20)
        ]));

        Assert.Equal(new MarketSummary("d", "5", "TLM", "WAX", 1_260, 300, 5, 20), market);
    }

    [Theory]
    [InlineData("TLM", "WAX")]
    [InlineData("WAX", "USDT")]
    [InlineData("AAA", "BBB")]
    public void Orientation_does_not_depend_on_trade_direction(string baseCode, string quoteCode)
    {
        Assert.True(PairOrientation.IsForward(baseCode, quoteCode));
        Assert.False(PairOrientation.IsForward(quoteCode, baseCode));
    }

    [Theory]
    [InlineData(null, null, 3)]
    [InlineData("d", "5", 1)]
    [InlineData("a2", "0", 1)]
    [InlineData("ad", "26", 1)]
    public async Task Market_queries_translate_to_sql(string? src, string? pairId, int expectedQueries)
    {
        var recorder = new QueryRecorder();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=unused").AddInterceptors(recorder, new NoConnection()).Options);

        Assert.Empty(await db.GetMarketSummariesAsync(0, src, pairId, default));
        Assert.Equal(expectedQueries, recorder.Queries.Count);
        Assert.All(recorder.Queries, sql => Assert.Contains("GROUP BY", sql));
    }

    [Theory]
    [InlineData("""{"code":500,"error":{"code":3050003,"what":"assert","details":[{"message":"slippage: below minimum"}]}}""", true)]
    [InlineData("""{"processed":{"except":{"code":3050003,"message":"assertion failure"}}}""", true)]
    [InlineData("""{"transaction_id":"ab","processed":{"except":null}}""", false)]
    [InlineData("<html>502 Bad Gateway</html>", false)]
    public void Only_chain_refusals_count_as_rejected_transactions(string body, bool rejected)
    {
        var error = Record.Exception(() => AntelopeHttpClient.ThrowIfRejected(body));
        Assert.Equal(rejected, error is AntelopeTransactionException);
    }

    private sealed class QueryRecorder : DbCommandInterceptor
    {
        public List<string> Queries { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Queries.Add(command.CommandText);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(new System.Data.DataTable().CreateDataReader()));
        }
    }

    private sealed class NoConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(InterceptionResult.Suppress());
    }
}
