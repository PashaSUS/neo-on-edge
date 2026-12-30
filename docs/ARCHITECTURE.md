# Architecture

## Data Flow

1. `WaxShipReader` ingests watched WAX actions, with Hyperion for catch-up and fallback.
2. `ActionDispatch` normalizes DEX events into PostgreSQL.
3. Workers derive candles and market statistics.
4. The API exposes catalog, balance, market, trade, and route endpoints.
5. The frontend compares direct Alcor quotes with NeoOnEdge and split routes.
6. Swaps execute by transferring the input token to `swap.alcor` or `swap.neo` with a route memo.

## Routing

`ChainPoolSource` keeps every Alcor, Defibox, Taco and NeftyBlocks pool in memory, read directly from the contracts' tables and refreshed every `CHAIN_POOL_REFRESH_SECONDS`. Pools a quote is about to use are read again first.

`RouteSearch` finds the best paths over those pools and `RouteSplitter` divides larger amounts over up to four paths that share no pool. Constant-product pools use the exchange's own formula; Alcor pools are walked tick by tick.

`RouteVerifier` runs each candidate on a node with `compute_transaction`, so a returned quote is what the contracts would pay at that moment. This also exposes transfer taxes and broken tokens; the failing pool, token or route is then avoided for a while. When no node can simulate, the quote is returned with `verified: false`.

Two Taco pools for the same pair cannot be told apart in a memo, so such pairs are left out.

## Token Exclusions

`route_excluded_tokens` stores contract/symbol pairs that must not pass through `swap.neo`. They are removed from the token catalog and the route search by exact contract and symbol.

## Signing Boundary

`NeoOnEdge.ArbitrageExecutor` is a separate .NET process using `SUS.EOS.Sharp`. It:

- receives only internal allow-listed transfer requests,
- serializes the standard token transfer ABI locally,
- signs the binary transaction locally,
- broadcasts through the configured WAX RPC endpoint.

Before automatic execution, the API calls the executor's authenticated preflight. It verifies RPC access, account permission existence, direct signing-key authority, local transfer serialization, and signature-envelope creation. Transfer errors identify whether failure happened during chain-info lookup, serialization/signing, or transaction broadcast.

The web API knows the account and executor shared secret, but not the private key.
