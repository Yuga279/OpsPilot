import * as React from 'react'
import type { DashboardTrendDay } from '../api/types'

// Severity is ordered, so it takes one hue stepped light→dark (validated as an ordinal ramp).
// Critical sits on the baseline so the series that matters most is comparable across days.
const severities = [
  { key: 'critical', label: 'Critical' },
  { key: 'high', label: 'High' },
  { key: 'medium', label: 'Medium' },
  { key: 'low', label: 'Low' },
] as const

type SeverityKey = (typeof severities)[number]['key']

const margin = { top: 22, right: 8, bottom: 26, left: 30 }
const plotHeight = 170
const gap = 2
const maxBarWidth = 24

function parseDay(value: string) {
  const [year, month, day] = value.split('-').map(Number)
  return new Date(year, month - 1, day)
}

const shortDate = (value: string) => parseDay(value).toLocaleDateString(undefined, { month: 'short', day: 'numeric' })
const longDate = (value: string) => parseDay(value).toLocaleDateString(undefined, { weekday: 'short', month: 'short', day: 'numeric' })
const totalOf = (day: DashboardTrendDay) => day.critical + day.high + day.medium + day.low

/** Integer tick step of 1, 2 or 5 × 10ⁿ giving at most four intervals. */
function tickStep(max: number) {
  const raw = Math.max(1, max / 4)
  const power = 10 ** Math.floor(Math.log10(raw))
  const step = [1, 2, 5, 10].map(m => m * power).find(s => s >= raw) ?? 10 * power
  return Math.max(1, Math.ceil(step))
}

/** A rectangle with 4px rounded corners at the data end and square at the baseline. */
function topRoundedRect(x: number, y: number, w: number, h: number) {
  const r = Math.min(4, h, w / 2)
  return `M${x},${y + h}V${y + r}Q${x},${y} ${x + r},${y}H${x + w - r}Q${x + w},${y} ${x + w},${y + r}V${y + h}Z`
}

function useWidth(ref: React.RefObject<HTMLDivElement | null>, fallback: number) {
  const [width, setWidth] = React.useState(fallback)
  React.useEffect(() => {
    const element = ref.current
    if (!element || typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(entries => {
      const next = Math.round(entries[0].contentRect.width)
      if (next > 0) setWidth(next)
    })
    observer.observe(element)
    return () => observer.disconnect()
  }, [ref])
  return width
}

export function TrendChart({ days, stale }: { days: DashboardTrendDay[]; stale: boolean }) {
  const containerRef = React.useRef<HTMLDivElement>(null)
  const width = useWidth(containerRef, 640)
  const [active, setActive] = React.useState<number | null>(null)
  const [view, setView] = React.useState<'chart' | 'table'>('chart')

  const totals = days.map(totalOf)
  const grandTotal = totals.reduce((sum, value) => sum + value, 0)
  const peak = Math.max(0, ...totals)
  const peakIndex = totals.lastIndexOf(peak)
  const step = tickStep(peak)
  const yMax = Math.max(step, Math.ceil(peak / step) * step)
  const ticks = Array.from({ length: yMax / step + 1 }, (_, i) => i * step)

  const plotWidth = Math.max(120, width - margin.left - margin.right)
  const slot = plotWidth / Math.max(1, days.length)
  const barWidth = Math.min(maxBarWidth, Math.max(4, slot * 0.62))
  const unit = plotHeight / yMax
  const y = (value: number) => margin.top + plotHeight - value * unit
  const xCenter = (index: number) => margin.left + slot * index + slot / 2
  const labelEvery = width < 480 ? 10 : 7

  const summary = grandTotal === 0
    ? 'No incidents were opened in the last 30 days.'
    : `${grandTotal} incident${grandTotal === 1 ? '' : 's'} opened in the last 30 days. Busiest day: ${longDate(days[peakIndex].date)}, with ${peak}.`

  function onKeyDown(event: React.KeyboardEvent) {
    const last = days.length - 1
    const current = active ?? last
    const next = event.key === 'ArrowLeft' ? Math.max(0, current - 1)
      : event.key === 'ArrowRight' ? Math.min(last, current + 1)
        : event.key === 'Home' ? 0
          : event.key === 'End' ? last
            : event.key === 'Escape' ? null : undefined
    if (next === undefined) return
    event.preventDefault()
    setActive(next)
  }

  const activeDay = active !== null ? days[active] : null
  // Anchor the tooltip beside the hovered column so it never covers that column; flip left near the right edge.
  const tooltipWidth = 170
  const tooltipStyle: React.CSSProperties | undefined = active === null ? undefined
    : xCenter(active) + slot / 2 + 6 + tooltipWidth > width
      ? { left: xCenter(active) - slot / 2 - 6, top: margin.top, transform: 'translateX(-100%)' }
      : { left: xCenter(active) + slot / 2 + 6, top: margin.top }

  return (
    <div className="trend">
      <div className="trend-toolbar">
        <ul className="trend-legend" aria-label="Severity">
          {severities.map(s => <li key={s.key}><span className={`trend-swatch seg-${s.key}`} aria-hidden="true" />{s.label}</li>)}
        </ul>
        <button type="button" className="text-button" aria-pressed={view === 'table'} onClick={() => setView(view === 'chart' ? 'table' : 'chart')}>
          {view === 'chart' ? 'View as table' : 'View as chart'}
        </button>
      </div>
      {view === 'table' ? (
        <div className="trend-table-wrap">
          <table className="trend-table">
            <caption>{summary} Days without incidents are omitted.</caption>
            <thead><tr><th scope="col">Date</th>{severities.map(s => <th scope="col" key={s.key}>{s.label}</th>)}<th scope="col">Total</th></tr></thead>
            <tbody>
              {days.filter(d => totalOf(d) > 0).reverse().map(d => (
                <tr key={d.date}><th scope="row">{longDate(d.date)}</th>{severities.map(s => <td key={s.key}>{d[s.key]}</td>)}<td>{totalOf(d)}</td></tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <div
          ref={containerRef}
          className={`trend-plot${stale ? ' is-stale' : ''}`}
          tabIndex={0}
          role="group"
          aria-label={`Incidents opened per day, by severity. ${summary} Use the left and right arrow keys to read each day.`}
          onKeyDown={onKeyDown}
          onFocus={() => setActive(current => current ?? days.length - 1)}
          onBlur={() => setActive(null)}
          onPointerLeave={() => setActive(null)}
        >
          <svg width={width} height={margin.top + plotHeight + margin.bottom} role="img" aria-label={summary}>
            {ticks.map(tick => (
              <g key={tick}>
                <line className={tick === 0 ? 'trend-baseline' : 'trend-grid'} x1={margin.left} x2={margin.left + plotWidth} y1={y(tick)} y2={y(tick)} />
                <text className="trend-axis" x={margin.left - 8} y={y(tick)} dy="0.32em" textAnchor="end">{tick}</text>
              </g>
            ))}
            {days.map((day, index) => {
              const x = xCenter(index) - barWidth / 2
              let cursor = y(0)
              const drawn = severities.filter(s => day[s.key] > 0)
              return (
                <g key={day.date}>
                  {active === index && <rect className="trend-hover" x={margin.left + slot * index} y={margin.top} width={slot} height={plotHeight} rx={4} />}
                  {drawn.map((s, i) => {
                    const height = day[s.key] * unit
                    const top = cursor - height
                    const bottom = i === 0 ? cursor : cursor - gap
                    cursor = top
                    const isTop = i === drawn.length - 1
                    return isTop
                      ? <path key={s.key} className={`seg-${s.key as SeverityKey}`} d={topRoundedRect(x, top, barWidth, bottom - top)} />
                      : <rect key={s.key} className={`seg-${s.key as SeverityKey}`} x={x} y={top} width={barWidth} height={Math.max(0, bottom - top)} />
                  })}
                  {index === peakIndex && peak > 0 && <text className="trend-peak" x={xCenter(index)} y={y(peak) - 6} textAnchor="middle">{peak}</text>}
                  {(days.length - 1 - index) % labelEvery === 0 && (
                    <text className="trend-axis" x={xCenter(index)} y={margin.top + plotHeight + 17} textAnchor="middle">{shortDate(day.date)}</text>
                  )}
                  <rect
                    className="trend-hit"
                    x={margin.left + slot * index}
                    y={margin.top}
                    width={slot}
                    height={plotHeight}
                    onPointerEnter={() => setActive(index)}
                    onPointerMove={() => setActive(index)}
                  />
                </g>
              )
            })}
          </svg>
          {activeDay && (
            <div className="trend-tooltip" role="status" style={tooltipStyle}>
              <strong className="trend-tooltip-date">{longDate(activeDay.date)}</strong>
              <ul>
                {severities.map(s => (
                  <li key={s.key}><span className={`trend-key seg-${s.key}`} aria-hidden="true" /><strong>{activeDay[s.key]}</strong><span>{s.label}</span></li>
                ))}
              </ul>
              <p><strong>{totalOf(activeDay)}</strong> opened</p>
            </div>
          )}
        </div>
      )}
    </div>
  )
}
