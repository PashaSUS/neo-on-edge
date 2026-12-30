using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using NeoOnEdge.Api.Services;
using NeoOnEdge.Core.Configuration;

namespace NeoOnEdge.Api.Controllers;

/// <summary>
/// GET /api/route?input=wax-eosio.token&amp;output=usdt-usdt.alcor&amp;amount=3000000000&amp;inputPrecision=8
///   &amp;receiver=myaccount.wam&amp;slippage=1&amp;maxHops=3
///
/// Returns up to three executable routes computed from live pool state on the chain:
///   alcor: Alcor pools only, sent straight to swap.alcor (no Neo fee)
///   neo:   one route through swap.neo that uses at least one other exchange
///   split: several transfers in one transaction, present only when it beats both
/// "best" names the one that pays most after all fees. "verified" is true when a node executed the route in a dry run.
/// </summary>
[ApiController]
[Route("api/route")]
public sealed class SwapRouteController(NeoRouteQuoteService quotes, IOptions<AppSettings> settings) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> GetRoute(
        [FromQuery] string input,
        [FromQuery] string output,
        [FromQuery] long amount,
        [FromQuery] string? receiver,
        [FromQuery] int? inputPrecision,
        [FromQuery] decimal slippage = 1,
        [FromQuery] int maxHops = 3,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(output) || amount <= 0)
            return BadRequest(new { message = "input, output and a positive amount are required." });
        if (slippage is < 0 or > 50)
            return BadRequest(new { message = "slippage must be between 0 and 50 percent." });

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            return Ok(await quotes.GetQuoteAsync(
                input, output, amount, inputPrecision,
                string.IsNullOrWhiteSpace(receiver) ? settings.Value.ContractAccount : receiver.Trim(),
                slippage, maxHops, timeout.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return StatusCode(503, new { message = "The WAX nodes are answering too slowly to quote right now. Try again shortly." });
        }
        catch (Services.Routing.WaxRpcException ex)
        {
            return StatusCode(503, new { message = $"Could not read the pools from the chain: {ex.Message}" });
        }
    }
}
