import type { AlcorRoute, RouteStepInfo, SwapRoute, TokenInfo } from '../api/neoEdgeApi'
import { amountText, assetUnits, formatUnits, parseUnits, trimZeros } from './amounts.ts'

export type RouteToken = Pick<TokenInfo, 'id' | 'symbol' | 'contract' | 'precision'> & { logoUrl?: string | null }
export type RouteSource = 'alcor' | 'neo' | 'split'

export type RouteStep = {
  id: string
  source: string
  label: string
  fromSymbol?: string
  fromContract?: string
  fromLogoUrl?: string | null
  toSymbol?: string
  toContract?: string
  toLogoUrl?: string | null
}

export type Transfer = { contract: string; quantity: string; memo: string }

/** A quote reduced to what gets signed, plus what the page shows about it. */
export type ExecutableRoute = {
  source: RouteSource
  receiver: string
  transfers: Transfer[]
  output: string
  outputRaw: bigint
  minReceived: string
  minRaw: bigint
  steps: RouteStep[]
  feeBps: number
  feeDetail: string
  priceImpact?: string
  /** True when a node executed the route in a dry run. */
  verified: boolean
}

export type RouteSet = {
  alcor: ExecutableRoute | null
  neo: ExecutableRoute | null
  split: ExecutableRoute | null
  best: RouteSource | null
  neoReason?: string | null
  splitReason?: string | null
}

export type RouteContext = {
  from: RouteToken
  to: RouteToken
  amountRaw: bigint
  receiver: string
  tokenById: (id: string) => RouteToken | undefined
}

const SOURCE_LABELS: Record<string, string> = {
  a2: 'Alcor',
  ad: 'Alcor order book',
  d: 'Defibox',
  t: 'Taco',
  a: 'ADEX',
  n: 'NeftyBlocks',
  wf: 'WaxFusion',
}

const UNVERIFIED_LIMIT = 2n

export function sourceLabel(source: string) {
  return SOURCE_LABELS[source] ?? source.toUpperCase()
}

export function parseRouteSteps(route: string): RouteStep[] {
  return route.split('-').map(part => part.trim()).filter(Boolean).map((part, index) => {
    const [id = part, source = ''] = part.split('@')
    return { id, source, label: source ? `${sourceLabel(source)} pool ${id}` : `Step ${index + 1}` }
  })
}

export function formatFee(bps: number) {
  return `${(Math.max(0, bps) / 100).toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 })}%`
}

/** The routes our own API computed from the chain. */
export function routesFromQuote(quote: SwapRoute, context: RouteContext): Omit<RouteSet, 'best'> {
  const quantity = asset(context.amountRaw, context.from)
  const { alcor, neo } = quote
  // A split that does not add up to the typed amount belongs to another request.
  const splitInput = quote.split?.legs.reduce((sum, leg) => sum + assetUnits(leg.inputAmount, context.from.precision), 0n)
  const split = splitInput === context.amountRaw ? quote.split : null
  return {
    alcor: alcor && {
      ...common('alcor', alcor.output, alcor.minReceived, context),
      transfers: [{ contract: 'swap.alcor', quantity, memo: alcor.memo }],
      steps: stepsOf(alcor.steps ?? [], context),
      feeBps: alcor.totalFeeBps ?? 0,
      feeDetail: `Pool fees ${formatFee(alcor.totalFeeBps ?? 0)}`,
      priceImpact: alcor.priceImpact,
      verified: alcor.verified ?? false,
    },
    neo: neo && {
      ...common('neo', neo.output, neo.minReceived, context),
      transfers: [{ contract: neo.contractAccount, quantity, memo: neo.memo }],
      steps: stepsOf(neo.steps, context),
      feeBps: neo.totalFeeBps,
      feeDetail: `Pool fees ${formatFee(neo.liquidityProviderFeeBps)} + Neo ${formatFee(neo.protocolFeeBps)} (${amountText(neo.estimatedProtocolFee)} ${context.to.symbol})`,
      priceImpact: neo.priceImpact,
      verified: neo.verified,
    },
    split: split && {
      ...common('split', split.output, split.minReceived, context),
      transfers: split.legs.map(leg => ({ contract: leg.contract, quantity: asset(assetUnits(leg.inputAmount, context.from.precision), context.from), memo: leg.memo })),
      steps: split.legs.flatMap((leg, index) => stepsOf(leg.steps, context, `Part ${index + 1} (${trimZeros(amountText(leg.inputAmount))} ${context.from.symbol}): `)),
      feeBps: split.totalFeeBps,
      feeDetail: split.legs.map(leg => `${leg.label} ${formatFee(leg.totalFeeBps)}`).join(', '),
      verified: split.verified,
    },
    neoReason: quote.neoReason,
    splitReason: quote.splitReason,
  }
}

/**
 * The route from Alcor's public API. It often divides an amount over several paths, and every path has its own memo:
 * the top-level memo only describes the first one.
 */
export function routeFromAlcorApi(route: AlcorRoute, context: RouteContext): ExecutableRoute | null {
  const parts = route.swaps?.length
    ? route.swaps
    : [{ input: formatUnits(context.amountRaw, context.from.precision), route: route.route, percent: 100, memo: route.memo }]
  const inputs = parts.map(part => assetUnits(part.input, context.from.precision))
  const complete = inputs.reduce((sum, input) => sum + input, 0n) === context.amountRaw && inputs.every(input => input > 0n)
  const addressed = parts.every(part => part.memo?.startsWith('swapexactin#') && part.memo.split('#')[2] === context.receiver)
  if (!complete || !addressed || assetUnits(route.output, context.to.precision) <= 0n) return null

  const fee = (id: number) => (route.pools?.[id]?.fee ?? 0) / 100
  const feeBps = parts.reduce((sum, part) => sum + part.percent / 100 * part.route.reduce((total, id) => total + fee(id), 0), 0)
  return {
    ...common('alcor', route.output, route.minReceived, context),
    transfers: parts.map((part, index) => ({ contract: 'swap.alcor', quantity: asset(inputs[index], context.from), memo: part.memo })),
    steps: parts.flatMap((part, index) => {
      let current = context.from.id
      const prefix = parts.length > 1 ? `Part ${index + 1} (${part.percent}%): ` : ''
      return part.route.map(id => {
        const pool = route.pools?.[id]
        const next = pool?.tokenA && pool.tokenB ? (pool.tokenA.id === current ? pool.tokenB.id : pool.tokenA.id) : undefined
        const step = {
          id: String(id), source: 'a2', label: `${prefix}Alcor pool ${id}`,
          ...(next ? { ...side('from', current, context), ...side('to', next, context) } : {}),
        }
        if (next) current = next
        return step
      })
    }),
    feeBps,
    feeDetail: `Pool fees ${formatFee(feeBps)}`,
    priceImpact: route.priceImpact,
    verified: false,
  }
}

export function combineRoutes(own: Omit<RouteSet, 'best'> | null, alcorApi: ExecutableRoute | null): RouteSet | null {
  if (!own && !alcorApi) return null

  const alcor = alcorApi && alcorApi.outputRaw > (own?.alcor?.outputRaw ?? 0n) ? alcorApi : own?.alcor ?? null
  // Without a dry run, a price far above Alcor's is more likely a broken token than a bargain.
  const plausible = (route: ExecutableRoute | null | undefined) =>
    route && (route.verified || !alcor || route.outputRaw <= alcor.outputRaw * UNVERIFIED_LIMIT) ? route : null
  const neo = plausible(own?.neo)
  const split = plausible(own?.split)
  const hidden = 'Hidden: the price could not be confirmed and looks too good.'
  const best = [alcor, neo, split].reduce<ExecutableRoute | null>(
    (top, route) => (route && route.outputRaw > (top?.outputRaw ?? 0n) ? route : top), null)

  return {
    alcor, neo, split, best: best?.source ?? null,
    neoReason: own?.neo && !neo ? hidden : own?.neoReason,
    splitReason: own?.split && !split ? hidden : own?.splitReason,
  }
}

/**
 * Decides what to sign after re-quoting. The minimum the user saw is a promise: a fresh route is used only when its own
 * minimum is at least as high, otherwise the route on screen is signed with its original minimum.
 */
export function routeToSign(shown: ExecutableRoute, fresh: ExecutableRoute | null): ExecutableRoute {
  if (!fresh) throw new Error('This route is no longer available. Wait for the next quote.')
  if (fresh.outputRaw < shown.minRaw)
    throw new Error(`The price moved: the swap now pays ${fresh.output}, below your minimum of ${shown.minReceived}.`)
  return fresh.minRaw >= shown.minRaw ? fresh : shown
}

export function manualTransfer(
  contract: string, from: RouteToken, to: RouteToken, amountRaw: bigint, minimum: string, route: string,
): Transfer {
  const path = route.trim()
  if (!/^[^\s@|,-]+@[a-z0-9]+(-[^\s@|,-]+@[a-z0-9]+)*$/.test(path)) throw new Error('Write the manual route as pool@source, for example 5@d.')
  const minRaw = parseUnits(minimum, to.precision)
  if (!minRaw) throw new Error('Enter the minimum you want to receive for the manual route.')
  return { contract, quantity: asset(amountRaw, from), memo: `swap,${minRaw},${to.symbol}@${to.contract}|${path}` }
}

function asset(raw: bigint, token: RouteToken) {
  return `${formatUnits(raw, token.precision)} ${token.symbol}`
}

function common(source: RouteSource, output: string, minReceived: string, { to, receiver }: RouteContext) {
  return {
    source, receiver,
    output: `${amountText(output)} ${to.symbol}`,
    outputRaw: assetUnits(output, to.precision),
    minReceived: `${amountText(minReceived)} ${to.symbol}`,
    minRaw: assetUnits(minReceived, to.precision),
  }
}

function stepsOf(steps: RouteStepInfo[], context: RouteContext, prefix = ''): RouteStep[] {
  return steps.map(step => ({
    id: step.pairId, source: step.src, label: `${prefix}${sourceLabel(step.src)} pool ${step.pairId}`,
    ...side('from', step.fromId, context), ...side('to', step.toId, context),
  }))
}

function side(kind: 'from' | 'to', id: string, { tokenById }: RouteContext): Partial<RouteStep> {
  const token = tokenById(id)
  const dash = id.indexOf('-')
  const symbol = token?.symbol ?? id.slice(0, dash).toUpperCase()
  const contract = token?.contract ?? id.slice(dash + 1)
  return kind === 'from'
    ? { fromSymbol: symbol, fromContract: contract, fromLogoUrl: token?.logoUrl }
    : { toSymbol: symbol, toContract: contract, toLogoUrl: token?.logoUrl }
}
