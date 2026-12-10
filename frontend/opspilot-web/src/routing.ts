import * as React from 'react'

export type Route =
  | { name: 'dashboard' }
  | { name: 'incidents' }
  | { name: 'incident-new' }
  | { name: 'incident'; id: string }
  | { name: 'knowledge' }
  | { name: 'document'; id: string }
  | { name: 'search' }
  | { name: 'approvals' }
  | { name: 'audit' }
  | { name: 'not-found' }

export type Section = 'dashboard' | 'incidents' | 'knowledge' | 'search' | 'approvals' | 'audit'

export const defaultHash = '#dashboard'

export function parseRoute(hash: string): Route {
  const path = (hash || defaultHash).replace(/^#\/?/, '')
  const [head, id, ...rest] = path.split('/')
  if (rest.length) return { name: 'not-found' }
  switch (head) {
    case '':
    case 'dashboard': return id ? { name: 'not-found' } : { name: 'dashboard' }
    case 'incidents':
      if (!id) return { name: 'incidents' }
      return id === 'new' ? { name: 'incident-new' } : { name: 'incident', id: decodeURIComponent(id) }
    case 'knowledge': return id ? { name: 'document', id: decodeURIComponent(id) } : { name: 'knowledge' }
    case 'search':
    case 'approvals':
    case 'audit': return id ? { name: 'not-found' } : { name: head }
    default: return { name: 'not-found' }
  }
}

export function sectionOf(route: Route): Section | null {
  switch (route.name) {
    case 'incident':
    case 'incident-new': return 'incidents'
    case 'document': return 'knowledge'
    case 'not-found': return null
    default: return route.name
  }
}

export function titleOf(route: Route): string {
  switch (route.name) {
    case 'dashboard': return 'Dashboard'
    case 'incidents': return 'Incidents'
    case 'incident-new': return 'New incident'
    case 'incident': return 'Incident'
    case 'knowledge': return 'Knowledge'
    case 'document': return 'Document'
    case 'search': return 'Search knowledge'
    case 'approvals': return 'Approvals'
    case 'audit': return 'Audit'
    case 'not-found': return 'Page not found'
  }
}

export function useHash() {
  const [hash, setHash] = React.useState(window.location.hash)
  React.useEffect(() => {
    const onChange = () => setHash(window.location.hash)
    window.addEventListener('hashchange', onChange)
    return () => window.removeEventListener('hashchange', onChange)
  }, [])
  return hash
}
