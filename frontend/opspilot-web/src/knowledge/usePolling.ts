import * as React from 'react'

/** Calls `refresh` every `intervalMs` while `active` is true. */
export function usePolling(active: boolean, refresh: () => void, intervalMs = 3000) {
  const latest = React.useRef(refresh)
  React.useEffect(() => { latest.current = refresh })
  React.useEffect(() => {
    if (!active) return
    const handle = setInterval(() => latest.current(), intervalMs)
    return () => clearInterval(handle)
  }, [active, intervalMs])
}
