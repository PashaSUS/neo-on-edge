/** Token amounts as whole raw units. JavaScript numbers lose digits above 2^53, which 8-decimal tokens reach quickly. */

/** Digits beyond the token's precision are dropped, never rounded up. Null when the text is not a plain number. */
export function parseUnits(value: string, precision: number): bigint | null {
  const match = /^(\d*)(?:\.(\d*))?$/.exec(value.trim())
  if (!match || (!match[1] && !match[2])) return null
  const fraction = (match[2] ?? '').slice(0, precision).padEnd(precision, '0')
  return BigInt((match[1] || '0') + fraction)
}

export function formatUnits(raw: bigint, precision: number): string {
  if (precision === 0) return raw.toString()
  const digits = raw.toString().padStart(precision + 1, '0')
  return `${digits.slice(0, -precision)}.${digits.slice(-precision)}`
}

/** "1.5000 USDT" or "1.5000" to raw units; 0 when missing or malformed. */
export function assetUnits(asset: string | undefined | null, precision: number): bigint {
  return parseUnits(amountText(asset), precision) ?? 0n
}

export function amountText(asset: string | undefined | null): string {
  return asset?.trim().split(/\s+/)[0] ?? ''
}

export function trimZeros(value: string): string {
  return value.includes('.') ? value.replace(/\.?0+$/, '') : value
}

/** Readable amount that keeps small values visible instead of rounding them to 0.0000. */
export function formatAmount(value: number): string {
  if (!Number.isFinite(value)) return '-'
  return Math.abs(value) >= 1
    ? value.toLocaleString(undefined, { maximumFractionDigits: 4 })
    : value.toLocaleString(undefined, { maximumSignificantDigits: 4 })
}
