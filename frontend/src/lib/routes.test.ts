import assert from 'node:assert/strict'
import { test } from 'node:test'
import type { AlcorRoute, SwapRoute } from '../api/neoEdgeApi'
import { assetUnits, formatAmount, formatUnits, parseUnits, trimZeros } from './amounts.ts'
import { combineRoutes, manualTransfer, routeFromAlcorApi, routesFromQuote, routeToSign } from './routes.ts'

const wax = { id: 'wax-eosio.token', symbol: 'WAX', contract: 'eosio.token', precision: 8 }
const usdt = { id: 'usdt-usdt.alcor', symbol: 'USDT', contract: 'usdt.alcor', precision: 4 }
const context = { from: wax, to: usdt, amountRaw: parseUnits('20000', 8)!, receiver: 'trader', tokenById: (id: string) => [wax, usdt].find(t => t.id === id) }

const part = (input: string, route: number[], output: string, percent: number) => ({
  input: `${input} WAX`, route, output: `${output} USDT`, percent, maxSent: input, minReceived: output,
  memo: `swapexactin#${route.join(',')}#trader#${output} USDT@usdt.alcor#0`,
})
// Shape of a real answer from Alcor for 20,000 WAX.
const alcorSplit: AlcorRoute = {
  route: [314, 1171], memo: 'swapexactin#314,1171#trader#54.0469 USDT@usdt.alcor#0',
  input: '20000.00000000', output: '54.5875', minReceived: '54.0469', maxSent: '20000.00000000', priceImpact: '3',
  pools: {
    314: { fee: 3000, tokenA: { id: wax.id }, tokenB: { id: 'waxusdc-eth.token' } },
    1171: { fee: 3000, tokenA: { id: 'waxusdc-eth.token' }, tokenB: { id: usdt.id } },
    1095: { fee: 3000, tokenA: { id: wax.id }, tokenB: { id: usdt.id } },
  },
  swaps: [part('11800.00000000', [314, 1171], '31.8827', 59), part('8200.00000000', [1095], '22.1642', 41)],
}

const ownQuote = (neoOutput: string, verified: boolean): SwapRoute => ({
  alcor: null, split: null, best: 'neo',
  neo: {
    output: neoOutput, minReceived: neoOutput, memo: 'swap,1,USDT@usdt.alcor|5@d', receiver: 'trader', contractAccount: 'swap.neo',
    protocolFeeBps: 50, liquidityProviderFeeBps: 30, totalFeeBps: 80, estimatedProtocolFee: '0.1000', priceImpact: '1', verified,
    steps: [{ src: 'd', pairId: '5', fromSymbol: 'WAX', toSymbol: 'USDT', fromId: wax.id, toId: usdt.id }],
  },
})
const neo = (output: string, verified = true) => routesFromQuote(ownQuote(output, verified), context)

test('amounts are exact and never rounded up', () => {
  assert.equal(parseUnits('123456789.12345678', 8), 12345678912345678n)
  assert.equal(parseUnits('0.99999', 4), 9999n)
  assert.equal(parseUnits('.5', 4), 5000n)
  assert.equal(parseUnits('7', 0), 7n)
  for (const bad of ['', '.', '1e5', '-1', '1,5', 'abc']) assert.equal(parseUnits(bad, 4), null)
  assert.equal(formatUnits(12345678912345678n, 8), '123456789.12345678')
  assert.equal(formatUnits(5n, 4), '0.0005')
  assert.equal(assetUnits('1.5000 USDT', 4), 15000n)
  assert.equal(trimZeros('100.00000000'), '100')
  assert.equal(trimZeros('100'), '100')
  assert.match(formatAmount(0.00001234), /1234/)
})

test('an Alcor route over several paths becomes one transfer per path', () => {
  const route = routeFromAlcorApi(alcorSplit, context)!
  assert.deepEqual(route.transfers.map(t => t.quantity), ['11800.00000000 WAX', '8200.00000000 WAX'])
  assert.deepEqual(route.transfers.map(t => t.memo.split('#')[1]), ['314,1171', '1095'])
  assert.equal(route.output, '54.5875 USDT')
  assert.deepEqual(route.steps.map(s => `${s.fromSymbol}>${s.toSymbol}`), ['WAX>WAXUSDC', 'WAXUSDC>USDT', 'WAX>USDT'])
  assert.ok(Math.abs(route.feeBps - 47.7) < 0.01)
})

test('a split signs one complete transfer per leg', () => {
  const leg = (source: 'neo' | 'alcor', inputAmount: string) => ({
    source, label: 'Alcor', contract: source === 'neo' ? 'swap.neo' : 'swap.alcor', receiver: 'trader', memo: source, inputAmount,
    output: '1.0000', minReceived: '0.9900', steps: [], totalFeeBps: 30,
  })
  const quote = (...inputs: string[]): SwapRoute => ({
    alcor: null, neo: null, best: 'split',
    split: { output: '2.0000', minReceived: '1.9800', receiver: 'trader', totalFeeBps: 30, verified: true, legs: [leg('neo', inputs[0]), leg('alcor', inputs[1])] },
  })
  assert.deepEqual(routesFromQuote(quote('12000.00000000', '8000.00000000'), context).split!.transfers, [
    { contract: 'swap.neo', quantity: '12000.00000000 WAX', memo: 'neo' },
    { contract: 'swap.alcor', quantity: '8000.00000000 WAX', memo: 'alcor' },
  ])
  assert.equal(routesFromQuote(quote('12000.00000000', '1.00000000'), context).split, null)
})

test('Alcor routes that miss part of the amount or pay someone else are refused', () => {
  assert.equal(routeFromAlcorApi({ ...alcorSplit, swaps: alcorSplit.swaps.slice(0, 1) }, context), null)
  assert.equal(routeFromAlcorApi(alcorSplit, { ...context, receiver: 'someoneelse' }), null)
})

test('the highest payout wins', () => {
  const alcor = routeFromAlcorApi(alcorSplit, context)
  assert.equal(combineRoutes(neo('60.0000'), alcor)!.best, 'neo')
  assert.equal(combineRoutes(neo('50.0000'), alcor)!.best, 'alcor')
  assert.equal(combineRoutes(null, null), null)
})

test('a price far above Alcor is trusted only after a dry run', () => {
  const alcor = routeFromAlcorApi(alcorSplit, context)
  assert.equal(combineRoutes(neo('200.0000', true), alcor)!.best, 'neo')
  const hidden = combineRoutes(neo('200.0000', false), alcor)!
  assert.equal(hidden.neo, null)
  assert.equal(hidden.best, 'alcor')
})

test('signing never lowers the minimum the user saw', () => {
  const route = (output: bigint, min: bigint) => ({ ...neo('1.0000').neo!, outputRaw: output, minRaw: min })
  const shown = route(100n, 99n)
  const better = route(101n, 100n)
  assert.equal(routeToSign(shown, better), better)
  assert.equal(routeToSign(shown, route(99n, 98n)), shown)
  assert.throws(() => routeToSign(shown, route(98n, 97n)), /price moved/)
  assert.throws(() => routeToSign(shown, null), /no longer available/)
})

test('manual routes need a valid path and a minimum', () => {
  const build = (min: string, path: string) => manualTransfer('swap.neo', wax, usdt, 100000000n, min, path)
  assert.deepEqual(build('0.0025', '5@d-USDWAXA@t'), { contract: 'swap.neo', quantity: '1.00000000 WAX', memo: 'swap,25,USDT@usdt.alcor|5@d-USDWAXA@t' })
  assert.throws(() => build('', '5@d'), /minimum/)
  assert.throws(() => build('0', '5@d'), /minimum/)
  assert.throws(() => build('1', '5'), /pool@source/)
})
