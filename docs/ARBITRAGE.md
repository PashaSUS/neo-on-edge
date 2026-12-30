# Arbitrage Runbook

## Quote-Only Mode

```dotenv
ARBITRAGE_SCANNER_ENABLED=true
ARBITRAGE_EXECUTION_ENABLED=false
ARBITRAGE_DISCORD_WEBHOOK_URL=https://discord.com/api/webhooks/...
```

This scans WAX round trips and reports opportunities without signing transactions.

## Automatic Mode

Use a dedicated account funded only with the amount intended for the scanner:

```dotenv
ARBITRAGE_SCANNER_ENABLED=true
ARBITRAGE_EXECUTION_ENABLED=true
ARBITRAGE_ACCOUNT=youraccount
ARBITRAGE_PERMISSION=active
ARBITRAGE_PRIVATE_KEY=PVT_K1_...
ARBITRAGE_EXECUTOR_SECRET=generate-a-long-random-secret
ARBITRAGE_MAX_EXECUTION_WAX=1
```

`deploy.bat` prompts for these values and hides private-key input. Start with a small execution cap.

The scanner and the signer both start with `WAX_RPC_ENDPOINT` and fall back to the comma-separated `WAX_RPC_ENDPOINTS`.

## Execution Sequence

A round trip is one transfer of WAX to `swap.neo`, whose memo describes the whole WAX -> ... -> WAX cycle.

1. Search the live on-chain pools for cycles that return more WAX than they cost, after the `swap.neo` fee.
2. Tune the input size, up to `ARBITRAGE_MAX_EXECUTION_WAX`.
3. Run the exact transaction on a node with `compute_transaction`. Nothing is signed or broadcast, and only cycles whose simulated payout is still profitable go on.
4. Acquire a Redis cooldown lock.
5. The signer runs the transaction once more, signs it and broadcasts it.

The memo carries a minimum return above the input. If the price moves before the transaction lands, the contract refuses it and the whole transaction is undone, so the account never ends up holding an intermediate token.

`GET /api/arbitrage/status` shows the result of the latest scan, including candidates the chain rejected in simulation.

## Executor responses

| Status | Meaning |
| --- | --- |
| 200 | The transaction was accepted, or had already been accepted. |
| 422 | The chain refused it, usually because the profit is gone. No funds moved. |
| 503 | No RPC endpoint answered. |
| 500 | Building or signing the transaction failed: check the key and permission. |

## Risk

A transaction is applied entirely or not at all, but it still uses the account's CPU and NET. Most price gaps are closed by other bots within seconds, so expect many scans without a trade.

`NEO_ROUTE_FEE_BPS` must equal the fee stored in the `swap.neo` contract (50 at the time of writing). Too low a value makes the scanner chase cycles that the chain then refuses.

The executor has no public Docker port and accepts only transfers to the configured `swap.neo` account and `swap.alcor`.
