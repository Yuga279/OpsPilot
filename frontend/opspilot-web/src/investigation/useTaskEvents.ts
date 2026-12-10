import * as React from 'react'
import { eventsUrl, getTask, listTaskEvents } from './api'
import { eventTypes, isActive } from './types'
import type { InvestigationEventResponse, TaskResponse } from './types'

export type StreamState = 'idle' | 'connecting' | 'live' | 'reconnecting' | 'polling' | 'ended'

export interface TaskEventsOptions {
  /** Called with the refreshed task once the stream has ended. */
  onTask?: (task: TaskResponse) => void
  maxSseFailures?: number
  reconnectDelayMs?: number
  pollIntervalMs?: number
}

export function useTaskEvents(taskId: string | null, options: TaskEventsOptions = {}) {
  // State is keyed by task id so a task change never shows the previous task's events.
  const [eventState, setEventState] = React.useState<{ taskId: string, items: InvestigationEventResponse[] } | null>(null)
  const [streamState, setStreamState] = React.useState<{ taskId: string, value: StreamState } | null>(null)
  const optionsRef = React.useRef(options)
  React.useEffect(() => { optionsRef.current = options })

  React.useEffect(() => {
    if (!taskId) return
    const id = taskId
    const setState = (value: StreamState) => setStreamState({ taskId: id, value })
    const setEvents = (update: (prev: InvestigationEventResponse[]) => InvestigationEventResponse[]) =>
      setEventState(prev => ({ taskId: id, items: update(prev?.taskId === id ? prev.items : []) }))
    let disposed = false
    let ended = false
    let lastSequence = 0
    let failures = 0
    let source: EventSource | null = null
    let timer: ReturnType<typeof setTimeout> | undefined
    let poller: ReturnType<typeof setInterval> | undefined
    const seen = new Set<number>()

    function add(items: InvestigationEventResponse[]): number {
      const fresh = items.filter(item => !seen.has(item.sequence))
      for (const item of fresh) {
        seen.add(item.sequence)
        lastSequence = Math.max(lastSequence, item.sequence)
      }
      if (fresh.length > 0 && !disposed) setEvents(prev => [...prev, ...fresh].sort((a, b) => a.sequence - b.sequence))

      return fresh.length
    }

    function stopTransports() {
      source?.close()
      source = null
      clearTimeout(timer)
      clearInterval(poller)
    }

    function finish(known?: TaskResponse) {
      if (ended || disposed) return
      ended = true
      stopTransports()
      setState('ended')
      const notify = (task: TaskResponse) => { if (!disposed) optionsRef.current.onTask?.(task) }
      if (known) notify(known)
      else void getTask(id).then(notify).catch(() => undefined)
    }

    function startPolling() {
      setState('polling')
      let busy = false
      const tick = async () => {
        if (busy || disposed || ended) return
        busy = true
        try {
          const list = await listTaskEvents(id, lastSequence)
          if (disposed || ended) return
          const fresh = add(list.items)
          const task = await getTask(id)
          if (!isActive(task.status) && fresh === 0) finish(task)
        } catch {
          // keep polling; the next tick retries
        } finally {
          busy = false
        }
      }
      poller = setInterval(() => void tick(), optionsRef.current.pollIntervalMs ?? 2000)
    }

    function connect() {
      if (disposed || ended) return
      const es = new EventSource(eventsUrl(id, lastSequence), { withCredentials: true })
      source = es
      es.onopen = () => {
        failures = 0
        setState('live')
      }
      const onEvent = (message: MessageEvent) => {
        try {
          const item = JSON.parse(String(message.data)) as InvestigationEventResponse
          if (typeof item.sequence === 'number') add([item])
        } catch {
          // ignore malformed frames
        }
      }
      for (const type of eventTypes) es.addEventListener(type, onEvent as EventListener)
      es.addEventListener('end', () => finish())
      es.onerror = () => {
        if (disposed || ended) return
        es.close()
        source = null
        failures += 1
        if (failures >= (optionsRef.current.maxSseFailures ?? 3)) {
          startPolling()
        } else {
          setState('reconnecting')
          timer = setTimeout(connect, (optionsRef.current.reconnectDelayMs ?? 1000) * failures)
        }
      }
    }

    connect()
    return () => {
      disposed = true
      stopTransports()
    }
  }, [taskId])

  const events = React.useMemo(() => (taskId && eventState?.taskId === taskId ? eventState.items : []), [taskId, eventState])
  const state: StreamState = !taskId ? 'idle' : streamState?.taskId === taskId ? streamState.value : 'connecting'
  return { events, state }
}
