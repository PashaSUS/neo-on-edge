import { useCallback, useMemo, useRef, useState } from "react";
import { useNavigate, useParams } from "react-router-dom";
import {
  keepPreviousData,
  useMutation,
  useQuery,
  useQueryClient,
} from "@tanstack/react-query";
import { api } from "../api/neoEdgeApi";
import type { Market, OwnedTokenInfo, TokenBalance } from "../api/neoEdgeApi";
import { KlineChartPanel } from "../components/charts";
import {
  BalanceText,
  QuoteCard,
  RoutePreferenceControl,
  RouteSummary,
  TokenSelect,
} from "../components/swap";
import type { RoutePreference, Token } from "../components/swap";
import {
  Badge,
  Button,
  Card,
  CardContent,
  CardHeader,
  CardTitle,
  Eyebrow,
  Input,
  Label,
  PageHeader,
  Select,
} from "../components/ui";
import { useDebouncedValue } from "../hooks/useDebouncedValue";
import { useSignalR } from "../hooks/useSignalR";
import {
  amountText,
  assetUnits,
  parseUnits,
  trimZeros,
} from "../lib/amounts";
import {
  combineRoutes,
  formatFee,
  manualTransfer,
  parseRouteSteps,
  routeFromAlcorApi,
  routesFromQuote,
  routeToSign,
} from "../lib/routes";
import type { ExecutableRoute, RouteSet, Transfer } from "../lib/routes";
import { useWallet } from "../lib/walletContext";
import { getErrorMessage, pushToast } from "../lib/toastStore";
import { cn } from "../lib/utils";

const WAX_TOKEN: Token = {
  contract: "eosio.token",
  symbol: "WAX",
  precision: 8,
  id: "wax-eosio.token",
  popularityScore: 10_000,
  isTrusted: true,
  logoUrl:
    "https://assets.coingecko.com/coins/images/1372/small/WAX_Coin_Tickers_P_512px.png",
};
const USDT_TOKEN: Token = {
  contract: "usdt.alcor",
  symbol: "USDT",
  precision: 4,
  id: "usdt-usdt.alcor",
  popularityScore: 9_500,
  isTrusted: true,
  logoUrl: "https://assets.coingecko.com/coins/images/325/small/Tether.png",
};
const FGL_TOKEN: Token = {
  contract: "fgltokenmgmt",
  symbol: "FGL",
  precision: 4,
  id: "fgl-fgltokenmgmt",
  popularityScore: 8_500,
  isTrusted: true,
};

const KNOWN_TOKENS = [WAX_TOKEN, USDT_TOKEN, FGL_TOKEN];
const DEFAULT_CONTRACT_ACCOUNT =
  import.meta.env.VITE_CONTRACT_ACCOUNT || "swap.neo";
const TOKEN_REFRESH_MIN_INTERVAL_MS = 5 * 60_000;
const QUOTE_INPUT_DEBOUNCE_MS = 650;
const QUOTE_REFRESH_INTERVAL_MS = 30_000;
const ROUTE_LABELS: Record<RoutePreference, string> = {
  best: "Best price",
  alcor: "Alcor router",
  neo: "NeoOnEdge",
  split: "Split route",
};

function chooseRoute(routes: RouteSet | null, preference: RoutePreference) {
  const source = preference === "best" ? routes?.best : preference;
  return (source && routes?.[source]) || null;
}

/** A token from the address bar that the catalog does not know (yet): shown by name, but never quoted or traded. */
function unknownToken(id: string): Token {
  const dash = id.indexOf("-");
  return {
    id,
    symbol: (dash > 0 ? id.slice(0, dash) : id).toUpperCase(),
    contract: dash > 0 ? id.slice(dash + 1) : "unknown contract",
    precision: 0,
  };
}

function compareTokens(a: Token, b: Token) {
  const aOwned = a.isOwned ? 1 : 0;
  const bOwned = b.isOwned ? 1 : 0;
  if (aOwned !== bOwned) return bOwned - aOwned;

  const aUsdValue = Number(a.usdValue ?? 0);
  const bUsdValue = Number(b.usdValue ?? 0);
  if (aUsdValue !== bUsdValue) return bUsdValue - aUsdValue;

  const aBalanceAmount = Number(a.balanceAmount ?? 0);
  const bBalanceAmount = Number(b.balanceAmount ?? 0);
  if (aBalanceAmount !== bBalanceAmount) return bBalanceAmount - aBalanceAmount;

  if (a.id === WAX_TOKEN.id) return -1;
  if (b.id === WAX_TOKEN.id) return 1;

  const popularity = (b.popularityScore ?? 0) - (a.popularityScore ?? 0);
  if (popularity !== 0) return popularity;

  if (!!a.isTrusted !== !!b.isTrusted) return a.isTrusted ? -1 : 1;
  return (
    a.symbol.localeCompare(b.symbol) || a.contract.localeCompare(b.contract)
  );
}

export default function SwapPage() {
  const queryClient = useQueryClient();
  const lastTokenRefreshAt = useRef(Date.now());
  const navigate = useNavigate();
  const { fromId, toId } = useParams<{ fromId?: string; toId?: string }>();
  const { actor, session, restoring, login } = useWallet();
  const [amount, setAmount] = useState("");
  const [minReturn, setMinReturn] = useState("");
  const [route, setRoute] = useState("");
  const [slippage, setSlippage] = useState(1);
  const [maxHops, setMaxHops] = useState(3);
  const [showChart, setShowChart] = useState(false);
  const [routePreference, setRoutePreferenceState] =
    useState<RoutePreference>("best");

  const setRoutePreference = useCallback((preference: RoutePreference) => {
    setRoutePreferenceState(preference);
  }, []);

  const tokenQuery = useQuery({
    queryKey: ["tokens"],
    queryFn: () => api.tokens(undefined, 5000),
    staleTime: 5 * 60_000,
    placeholderData: keepPreviousData,
    meta: { errorTitle: "Token list failed" },
  });

  const ownedTokensQuery = useQuery<OwnedTokenInfo[]>({
    queryKey: ["owned-tokens", actor],
    queryFn: () => api.ownedTokens(actor, 250),
    enabled: Boolean(actor),
    staleTime: 20_000,
    meta: { errorTitle: "Wallet tokens failed to load", toast: false },
  });

  useSignalR<Partial<Token>>(
    "SubscribeTokens",
    "UnsubscribeTokens",
    "tokens",
    [],
    (token) => {
      if (!token.contract || !token.symbol) return;
      const now = Date.now();
      if (now - lastTokenRefreshAt.current < TOKEN_REFRESH_MIN_INTERVAL_MS)
        return;

      lastTokenRefreshAt.current = now;
      queryClient.invalidateQueries({ queryKey: ["tokens"] });
    },
  );

  const tokenOptions = useMemo(() => {
    const merged = new Map<string, Token>();
    for (const token of KNOWN_TOKENS) merged.set(token.id, token);
    for (const token of tokenQuery.data ?? []) {
      if (token.contract && token.symbol) merged.set(token.id, token);
    }
    for (const token of ownedTokensQuery.data ?? []) {
      if (!token.contract || !token.symbol) continue;
      const current = merged.get(token.id);
      merged.set(token.id, {
        ...token,
        source: current?.source ?? token.source,
        logoUrl: current?.logoUrl ?? token.logoUrl,
        popularityScore: current?.popularityScore ?? token.popularityScore,
        isTrusted: current?.isTrusted ?? token.isTrusted,
        isOwned: true,
      });
    }
    return [...merged.values()].sort(compareTokens);
  }, [ownedTokensQuery.data, tokenQuery.data]);

  const tokensById = useMemo(
    () => new Map(tokenOptions.map((token) => [token.id, token])),
    [tokenOptions],
  );
  const wantedFromId = fromId ?? WAX_TOKEN.id;
  const wantedToId =
    toId ?? (wantedFromId === USDT_TOKEN.id ? WAX_TOKEN.id : USDT_TOKEN.id);
  const knownFrom = tokensById.get(wantedFromId);
  const knownTo = tokensById.get(wantedToId);
  const tokensKnown = Boolean(knownFrom && knownTo);
  const fromToken = useMemo(
    () => knownFrom ?? unknownToken(wantedFromId),
    [knownFrom, wantedFromId],
  );
  const toToken = useMemo(
    () => knownTo ?? unknownToken(wantedToId),
    [knownTo, wantedToId],
  );

  const showPair = useCallback(
    (nextFrom: Token, nextTo: Token) => {
      setMinReturn("");
      setRoute("");
      navigate(
        `/swap/${encodeURIComponent(nextFrom.id)}/${encodeURIComponent(nextTo.id)}`,
        { replace: true },
      );
    },
    [navigate],
  );
  // Choosing the token that is already on the other side means the user wants the opposite direction.
  const chooseFromToken = (token: Token) =>
    showPair(token, token.id === toToken.id ? fromToken : toToken);
  const chooseToToken = (token: Token) =>
    showPair(token.id === fromToken.id ? toToken : fromToken, token);
  const flipTokens = () => {
    setAmount(selectedRoute ? trimZeros(amountText(selectedRoute.output)) : "");
    showPair(toToken, fromToken);
  };

  const rawAmount = useMemo(
    () => (tokensKnown ? (parseUnits(amount, fromToken.precision) ?? 0n) : 0n),
    [amount, fromToken.precision, tokensKnown],
  );
  const quotedKey = useDebouncedValue(
    rawAmount.toString(),
    QUOTE_INPUT_DEBOUNCE_MS,
  );
  const quoteInputSettled = quotedKey === rawAmount.toString();
  const quoteReceiver = actor || DEFAULT_CONTRACT_ACCOUNT;

  const balanceTokenIds = useMemo(
    () => [...new Set([fromToken.id, toToken.id])],
    [fromToken.id, toToken.id],
  );

  const balancesQuery = useQuery<TokenBalance[]>({
    queryKey: ["balances", actor, balanceTokenIds],
    queryFn: () => api.balances(actor, balanceTokenIds),
    enabled: Boolean(actor) && balanceTokenIds.length > 0,
    refetchInterval: actor ? 20_000 : false,
    meta: { errorTitle: "Balances failed to load", toast: false },
  });

  const balanceByTokenId = useMemo(
    () =>
      new Map(
        (balancesQuery.data ?? []).map((balance) => [balance.id, balance]),
      ),
    [balancesQuery.data],
  );
  const fromBalance = balanceByTokenId.get(fromToken.id);
  const toBalance = balanceByTokenId.get(toToken.id);
  const maxInputAmount =
    fromBalance && !fromBalance.error
      ? trimZeros(amountText(fromBalance.asset))
      : "";
  const canUseMaxAmount = Boolean(actor && Number(maxInputAmount) > 0);
  const insufficientBalance = Boolean(
    actor &&
      fromBalance &&
      !fromBalance.error &&
      rawAmount > assetUnits(fromBalance.asset, fromToken.precision),
  );

  const quoteEnabled =
    quoteInputSettled && rawAmount > 0n && fromToken.id !== toToken.id;
  const quoteRequest = {
    input: fromToken.id,
    output: toToken.id,
    amount: rawAmount,
    receiver: quoteReceiver,
    inputPrecision: fromToken.precision,
    slippage,
    maxHops,
  };
  const quoteKey = [
    fromToken.id,
    toToken.id,
    quotedKey,
    fromToken.precision,
    quoteReceiver,
    slippage,
    maxHops,
  ];
  const neoQuoteQuery = useQuery({
    queryKey: ["swap-route", ...quoteKey],
    queryFn: ({ signal }) => api.route(quoteRequest, signal),
    enabled: quoteEnabled,
    refetchInterval: quoteEnabled ? QUOTE_REFRESH_INTERVAL_MS : false,
    meta: { errorTitle: "NeoOnEdge quote failed", toast: false },
  });
  const alcorRouteQuery = useQuery({
    queryKey: ["alcor-route", ...quoteKey],
    queryFn: ({ signal }) => api.alcorRoute(quoteRequest, signal),
    enabled: quoteEnabled,
    refetchInterval: quoteEnabled ? QUOTE_REFRESH_INTERVAL_MS : false,
    // Our own API also returns an Alcor route, so this one is only a second opinion.
    retry: false,
    meta: { errorTitle: "Alcor route failed", toast: false },
  });

  const chartMarketsQuery = useQuery<Market[]>({
    queryKey: ["markets"],
    queryFn: () => api.markets(),
    enabled: showChart && fromToken.id !== toToken.id,
    staleTime: 30_000,
    meta: { errorTitle: "Chart markets failed to load", toast: false },
  });

  const refreshAfterSwap = useCallback(async () => {
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: ["balances"] }),
      queryClient.invalidateQueries({ queryKey: ["owned-tokens"] }),
      queryClient.invalidateQueries({ queryKey: ["swap-route"] }),
      queryClient.invalidateQueries({ queryKey: ["alcor-route"] }),
      queryClient.invalidateQueries({ queryKey: ["markets"] }),
      queryClient.invalidateQueries({ queryKey: ["trades"] }),
      queryClient.invalidateQueries({ queryKey: ["klines"] }),
      queryClient.invalidateQueries({ queryKey: ["portfolio-swaps"] }),
      queryClient.invalidateQueries({ queryKey: ["portfolio-limit-orders"] }),
    ]);
  }, [queryClient]);

  const buildRoutes = useCallback(
    (
      neo: Awaited<ReturnType<typeof api.route>> | undefined,
      alcor: Awaited<ReturnType<typeof api.alcorRoute>> | undefined,
    ) => {
      const context = {
        from: fromToken,
        to: toToken,
        amountRaw: rawAmount,
        receiver: quoteReceiver,
        tokenById: (id: string) => tokensById.get(id),
      };
      return combineRoutes(
        neo ? routesFromQuote(neo, context) : null,
        alcor ? routeFromAlcorApi(alcor, context) : null,
      );
    },
    [fromToken, quoteReceiver, rawAmount, toToken, tokensById],
  );
  const routes = useMemo(
    () =>
      quoteEnabled ? buildRoutes(neoQuoteQuery.data, alcorRouteQuery.data) : null,
    [alcorRouteQuery.data, buildRoutes, neoQuoteQuery.data, quoteEnabled],
  );
  const quoteFetching = neoQuoteQuery.isFetching || alcorRouteQuery.isFetching;
  const routeIsLoading = rawAmount > 0n && (!quoteInputSettled || quoteFetching);

  const hasManualRoute = route.trim().length > 0;
  const manualRouteSteps = useMemo(() => parseRouteSteps(route), [route]);
  const selectedRoute = chooseRoute(routes, routePreference);
  const receivePreview = hasManualRoute
    ? ""
    : amountText(selectedRoute?.output);
  const indexedNeoChartMarket = useMemo(() => {
    const fromSymbol = fromToken.symbol.toUpperCase();
    const toSymbol = toToken.symbol.toUpperCase();

    return chartMarketsQuery.data
      ?.filter((market) => {
        const tokenA = market.tokenA.toUpperCase();
        const tokenB = market.tokenB.toUpperCase();
        return (
          (tokenA === fromSymbol && tokenB === toSymbol) ||
          (tokenA === toSymbol && tokenB === fromSymbol)
        );
      })
      .sort(
        (a, b) =>
          Number(b.tradeCount) - Number(a.tradeCount) ||
          Number(b.lastTrade) - Number(a.lastTrade),
      )[0];
  }, [chartMarketsQuery.data, fromToken.symbol, toToken.symbol]);
  const neoSteps = routes?.neo?.steps ?? [];
  const quotedNeoChartMarket =
    neoSteps.length === 1
      ? { src: neoSteps[0].source, pairId: neoSteps[0].id }
      : undefined;
  const neoChartMarket = quotedNeoChartMarket ??
    (indexedNeoChartMarket
      ? {
          src: indexedNeoChartMarket.src,
          pairId: indexedNeoChartMarket.pairId,
        }
      : undefined);
  const manualRouteHint =
    manualRouteSteps.length > 0
      ? `${manualRouteSteps.length} hop${manualRouteSteps.length === 1 ? "" : "s"}: ${manualRouteSteps.map((step) => step.label).join(" -> ")}`
      : "Example: 5@d means Defibox pool 5. A manual route replaces the quoted one.";

  /** Quotes again right before signing, so the wallet never gets a route that is already out of date. */
  const refreshRoute = async (
    shown: ExecutableRoute,
  ): Promise<ExecutableRoute> => {
    const [neo, alcor] = await Promise.allSettled([
      api.route(quoteRequest),
      api.alcorRoute(quoteRequest),
    ]);
    const fresh = buildRoutes(
      neo.status === "fulfilled" ? neo.value : undefined,
      alcor.status === "fulfilled" ? alcor.value : undefined,
    );
    if (!fresh && neo.status === "rejected") throw neo.reason;
    return routeToSign(
      shown,
      chooseRoute(fresh, routePreference === "best" ? "best" : shown.source),
    );
  };

  const connectMutation = useMutation({
    mutationFn: login,
    meta: { errorTitle: "Wallet connection failed" },
    onSuccess: (session) => {
      const nextActor = session.actor.toString();
      pushToast({
        type: "success",
        title: "Wallet connected",
        message: nextActor,
      });
    },
  });

  const swapMutation = useMutation({
    mutationFn: async () => {
      if (!session) throw new Error("Connect your wallet before swapping.");
      if (rawAmount <= 0n || !quoteInputSettled)
        throw new Error("Enter a valid input amount.");

      const actorName = session.actor.toString();
      let transfers: Transfer[];
      if (hasManualRoute) {
        transfers = [
          manualTransfer(
            DEFAULT_CONTRACT_ACCOUNT,
            fromToken,
            toToken,
            rawAmount,
            minReturn,
            route,
          ),
        ];
      } else {
        if (!selectedRoute)
          throw new Error("No route is available yet. Wait for the quote.");
        const signing = await refreshRoute(selectedRoute);
        if (signing.receiver !== actorName)
          throw new Error(
            "The quote was made for another account. Wait for the next quote.",
          );
        transfers = signing.transfers;
      }

      await session.transact({
        actions: transfers.map((transfer) => ({
          account: fromToken.contract,
          name: "transfer",
          authorization: [
            { actor: session.actor, permission: session.permission },
          ],
          data: {
            from: actorName,
            to: transfer.contract,
            quantity: transfer.quantity,
            memo: transfer.memo,
          },
        })),
      });
      return [...new Set(transfers.map((transfer) => transfer.contract))].join(
        " and ",
      );
    },
    meta: { errorTitle: "Swap failed" },
    onSuccess: async (executionContract) => {
      setAmount("");
      void refreshAfterSwap();
      pushToast({
        type: "success",
        title: "Swap submitted",
        message: `Transfer sent to ${executionContract}`,
      });
    },
  });

  const quoteLabel = hasManualRoute
    ? "Manual route"
    : routeIsLoading && !routes
      ? "Finding routes..."
      : selectedRoute
        ? `Selected route: ${ROUTE_LABELS[selectedRoute.source]}`
        : rawAmount > 0n
          ? `${ROUTE_LABELS[routePreference]} unavailable`
          : "Quote preview";
  const quoteDetail =
    neoQuoteQuery.isError && quoteEnabled
      ? `NeoOnEdge quote failed: ${getErrorMessage(neoQuoteQuery.error)}`
      : hasManualRoute
        ? "The output of a manual route is not quoted. Only your minimum protects it."
        : selectedRoute
          ? [
              selectedRoute.transfers.length > 1
                ? `Sends ${selectedRoute.transfers.length} transfers in one transaction.`
                : `Sends one transfer to ${selectedRoute.transfers[0].contract}.`,
              selectedRoute.verified
                ? "Confirmed by a dry run on a WAX node."
                : "Not confirmed by a dry run; your minimum still applies.",
            ].join(" ")
          : "Quotes refresh automatically while the form is ready.";
  const buttonText = swapMutation.isPending
    ? "Submitting..."
    : !tokensKnown
      ? tokenQuery.isFetching
        ? "Loading tokens..."
        : "Unknown token"
      : rawAmount <= 0n
        ? "Enter an amount"
        : !actor
          ? "Connect wallet to swap"
          : insufficientBalance
            ? `Not enough ${fromToken.symbol}`
            : hasManualRoute
              ? "Swap via manual route"
              : selectedRoute
                ? `Swap via ${ROUTE_LABELS[selectedRoute.source]}`
                : routeIsLoading
                  ? "Finding routes..."
                  : "No route found";
  const canSubmit =
    rawAmount > 0n &&
    quoteInputSettled &&
    !swapMutation.isPending &&
    (!actor
      ? !connectMutation.isPending && !restoring
      : !insufficientBalance && (hasManualRoute || Boolean(selectedRoute)));

  const cards = (["alcor", "neo", "split"] as const).map((source) => {
    const quoted = routes?.[source] ?? null;
    const selected = !hasManualRoute && selectedRoute?.source === source;
    const winner = routes?.best === source;
    const reason =
      source === "neo"
        ? routes?.neoReason
        : source === "split"
          ? routes?.splitReason
          : undefined;
    return (
      <QuoteCard
        key={source}
        title={ROUTE_LABELS[source]}
        winner={winner}
        selected={selected}
        loading={routeIsLoading && !quoted}
        badge={winner ? "Best" : selected ? "Selected" : undefined}
        value={quoted?.output ?? "-"}
        detail={
          quoted
            ? `${quoted.steps.length} pool${quoted.steps.length === 1 ? "" : "s"} - Min ${quoted.minReceived}`
            : routeIsLoading
              ? "Checking route"
              : reason || (rawAmount > 0n ? "No route" : "Enter an amount")
        }
        fee={quoted ? `~${formatFee(quoted.feeBps)} fees` : undefined}
        onSelect={() => setRoutePreference(source)}
      />
    );
  });

  return (
    <div className="grid gap-5">
      <PageHeader
        eyebrow="WAX liquidity router"
        title="Swap with route comparison"
        description="Compares Alcor's router with routes across Alcor, Defibox, Taco and NeftyBlocks, using live pools."
        action={
          <div className="flex flex-wrap items-center justify-end gap-2">
            <Button
              variant="secondary"
              type="button"
              onClick={() => setShowChart((current) => !current)}
            >
              {showChart ? "Hide chart" : "Show chart"}
            </Button>
            <Badge variant={tokenQuery.isError ? "warning" : "success"}>
              {tokenOptions.length} tokens available
            </Badge>
          </div>
        }
      />
      {showChart && (
        <Card>
          <CardHeader>
            <div>
              <Eyebrow>Pair chart</Eyebrow>
              <CardTitle>
                {fromToken.symbol} / {toToken.symbol}
              </CardTitle>
            </div>
            <Badge variant="muted">
              {fromToken.id} - {toToken.id}
            </Badge>
          </CardHeader>
          <CardContent>
            <KlineChartPanel
              neo={neoChartMarket}
              tokenA={fromToken.id}
              tokenB={toToken.id}
              defaultSource="alcor"
              height={320}
              compact
            />
          </CardContent>
        </Card>
      )}

      <div className="grid gap-5 lg:grid-cols-[0.95fr_1.05fr]">
        <Card>
          <CardHeader>
            <div>
              <Eyebrow>Trade ticket</Eyebrow>
              <CardTitle>Instant swap</CardTitle>
            </div>
            <Button
              variant="secondary"
              type="button"
              onClick={() => connectMutation.mutate()}
              disabled={connectMutation.isPending || restoring}
            >
              {actor
                ? actor
                : restoring
                  ? "Restoring..."
                  : connectMutation.isPending
                    ? "Connecting..."
                    : "Connect wallet"}
            </Button>
          </CardHeader>

          <CardContent className="grid gap-4">
            <div className="rounded-lg border border-zinc-800 bg-zinc-900/70 p-4">
              <div className="flex items-center justify-between gap-3">
                <Label className="mb-0">From</Label>
                <TokenSelect
                  label="From token"
                  value={fromToken}
                  tokens={tokenOptions}
                  onChange={chooseFromToken}
                />
              </div>
              <div className="mt-3 flex items-center gap-3">
                <Input
                  className="h-14 min-w-0 flex-1 border-0 bg-transparent px-0 text-3xl font-black focus:ring-0"
                  placeholder="0.0"
                  value={amount}
                  onChange={(e) => {
                    const next = e.target.value.replace(",", ".");
                    if (/^\d*\.?\d*$/.test(next)) setAmount(next);
                  }}
                  inputMode="decimal"
                />
                <Button
                  className="shrink-0"
                  variant="secondary"
                  size="sm"
                  type="button"
                  onClick={() => setAmount(maxInputAmount)}
                  disabled={
                    !canUseMaxAmount ||
                    (balancesQuery.isFetching && !fromBalance)
                  }
                >
                  Max
                </Button>
              </div>
              <div className="mt-2 flex flex-wrap items-center justify-between gap-2 text-xs text-zinc-500">
                <span>Contract: {fromToken.contract}</span>
                <BalanceText
                  actor={actor}
                  balance={fromBalance}
                  loading={balancesQuery.isFetching}
                  token={fromToken}
                />
              </div>
            </div>

            <div className="-my-2 flex justify-center">
              <Button
                className="rounded-full px-4"
                variant="secondary"
                size="sm"
                type="button"
                onClick={flipTokens}
                disabled={fromToken.id === toToken.id}
                aria-label="Flip from and to tokens"
              >
                Flip
              </Button>
            </div>

            <div className="rounded-lg border border-zinc-800 bg-zinc-900/70 p-4">
              <div className="flex items-center justify-between gap-3">
                <Label className="mb-0">To</Label>
                <TokenSelect
                  label="To token"
                  value={toToken}
                  tokens={tokenOptions}
                  onChange={chooseToToken}
                />
              </div>
              <div className="mt-3 flex min-h-14 items-end justify-between gap-3 border-0 bg-transparent px-0">
                <strong
                  className={cn(
                    "min-w-0 truncate text-3xl font-black text-zinc-50",
                    !receivePreview && "text-zinc-600!",
                  )}
                >
                  {receivePreview || "0.0"}
                </strong>
                <span className="shrink-0 pb-1 text-sm font-bold text-zinc-500">
                  {toToken.symbol}
                </span>
              </div>
              <div className="mt-2 flex flex-wrap items-center justify-between gap-2 text-xs text-zinc-500">
                <span>Contract: {toToken.contract}</span>
                <BalanceText
                  actor={actor}
                  balance={toBalance}
                  loading={balancesQuery.isFetching}
                  token={toToken}
                />
              </div>
            </div>

            {tokenQuery.isError && (
              <p className="text-sm text-amber-200">
                Using fallback tokens: {getErrorMessage(tokenQuery.error)}
              </p>
            )}
            {tokenQuery.isFetching && (
              <p className="text-xs text-zinc-500">
                Refreshing token catalog...
              </p>
            )}

            <div>
              <Label>Route preference</Label>
              <RoutePreferenceControl
                value={routePreference}
                onChange={setRoutePreference}
                hasAmount={rawAmount > 0n}
                loading={routeIsLoading}
                alcorAvailable={Boolean(routes?.alcor)}
                neoAvailable={Boolean(routes?.neo)}
                splitAvailable={Boolean(routes?.split)}
              />
            </div>

            <div className="grid gap-3 sm:grid-cols-2">
              <div>
                <Label>Slippage</Label>
                <Select
                  value={slippage}
                  onChange={(e) => setSlippage(Number(e.target.value))}
                >
                  <option value={0.25}>0.25%</option>
                  <option value={0.5}>0.5%</option>
                  <option value={1}>1%</option>
                  <option value={2}>2%</option>
                  <option value={3}>3%</option>
                  <option value={5}>5%</option>
                  <option value={10}>10%</option>
                </Select>
              </div>
              <div>
                <Label>Max hops</Label>
                <Select
                  value={maxHops}
                  onChange={(e) => setMaxHops(Number(e.target.value))}
                >
                  <option value={1}>1</option>
                  <option value={2}>2</option>
                  <option value={3}>3</option>
                  <option value={4}>4</option>
                </Select>
              </div>
            </div>

            <details className="rounded-lg border border-zinc-800 bg-zinc-900/50 p-4">
              <summary className="cursor-pointer text-sm font-semibold text-zinc-200">
                Manual {DEFAULT_CONTRACT_ACCOUNT} route fallback
              </summary>
              <div className="mt-4 grid gap-3 sm:grid-cols-2">
                <div>
                  <Label>Minimum received ({toToken.symbol})</Label>
                  <Input
                    placeholder="0.0"
                    value={minReturn}
                    onChange={(e) => setMinReturn(e.target.value)}
                    inputMode="decimal"
                  />
                </div>
                <div>
                  <Label>Route steps</Label>
                  <Input
                    className="font-mono"
                    placeholder="5@d"
                    value={route}
                    onChange={(e) => setRoute(e.target.value)}
                  />
                </div>
              </div>
              <p className="mt-3 text-xs text-zinc-500">{manualRouteHint}</p>
            </details>

            <Button
              className="w-full"
              type="button"
              onClick={() =>
                actor ? swapMutation.mutate() : connectMutation.mutate()
              }
              disabled={!canSubmit}
            >
              {buttonText}
            </Button>
            {swapMutation.isError && (
              <p className="text-sm text-red-300">
                {getErrorMessage(swapMutation.error)}
              </p>
            )}
          </CardContent>
        </Card>

        <Card>
          <CardHeader>
            <div className="flex items-center gap-3">
              <span
                className={cn(
                  "h-3 w-3 rounded-full bg-zinc-600 ring-4 ring-zinc-600/20",
                  quoteFetching && "bg-amber-400! ring-amber-400/20!",
                  selectedRoute &&
                    !quoteFetching &&
                    "bg-teal-400! ring-teal-400/20!",
                )}
              />
              <div>
                <CardTitle className="text-base">{quoteLabel}</CardTitle>
                <p className="mt-1 text-sm text-zinc-400">{quoteDetail}</p>
              </div>
            </div>
          </CardHeader>

          <CardContent className="grid gap-4">
            <div className="grid gap-3 xl:grid-cols-3">{cards}</div>

            <RouteSummary
              contract={
                hasManualRoute
                  ? DEFAULT_CONTRACT_ACCOUNT
                  : [
                      ...new Set(
                        selectedRoute?.transfers.map((t) => t.contract),
                      ),
                    ].join(", ") || "-"
              }
              memo={
                hasManualRoute
                  ? `${toToken.symbol}@${toToken.contract}|${route}`
                  : (selectedRoute?.transfers.map((t) => t.memo).join("\n") ??
                    "")
              }
              output={hasManualRoute ? undefined : selectedRoute?.output}
              minReceived={
                hasManualRoute
                  ? `${minReturn || "0"} ${toToken.symbol}`
                  : selectedRoute?.minReceived
              }
              fee={
                !hasManualRoute && selectedRoute
                  ? `~${formatFee(selectedRoute.feeBps)}`
                  : undefined
              }
              feeDetail={hasManualRoute ? undefined : selectedRoute?.feeDetail}
              priceImpact={
                hasManualRoute ? undefined : selectedRoute?.priceImpact
              }
              steps={
                hasManualRoute ? manualRouteSteps : (selectedRoute?.steps ?? [])
              }
              receiver={quoteReceiver}
            />
          </CardContent>
        </Card>
      </div>
    </div>
  );
}
