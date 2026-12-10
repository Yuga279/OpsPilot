export function evidenceAnchor(id: string): string {
  return `evidence-${id}`
}

export function describeTrend(label: string, unit: string, values: number[]): string {
  const first = values[0]
  const last = values[values.length - 1]
  const peak = Math.max(...values)
  const direction = last > first * 1.05 ? 'rose' : last < first * 0.95 ? 'fell' : 'stayed roughly flat'
  const change = direction === 'stayed roughly flat' ? `${direction} at ${Math.round(last)}${unit}` : `${direction} from ${Math.round(first)}${unit} to ${Math.round(last)}${unit}`
  return `${label} ${change} over ${values.length} minutes, peak ${Math.round(peak)}${unit}`
}
