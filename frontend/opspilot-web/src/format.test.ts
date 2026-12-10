import { describe, expect, it } from 'vitest'
import { formatDuration, formatRelative, humanize } from './format'
import { parseRoute, sectionOf } from './routing'

describe('humanize', () => {
  it('splits enum names into sentence case', () => {
    expect(humanize('AwaitingApproval')).toBe('Awaiting approval')
    expect(humanize('New')).toBe('New')
  })
})

describe('formatRelative', () => {
  const now = Date.parse('2026-12-10T12:00:00Z')
  it('describes recent and older times', () => {
    expect(formatRelative('2026-12-10T11:59:50Z', now)).toBe('just now')
    expect(formatRelative('2026-12-10T11:55:00Z', now)).toMatch(/5 minutes ago/)
    expect(formatRelative('2026-12-09T12:00:00Z', now)).toMatch(/yesterday|1 day ago/)
  })
})

describe('parseRoute', () => {
  it('defaults to the dashboard', () => {
    expect(parseRoute('')).toEqual({ name: 'dashboard' })
    expect(parseRoute('#')).toEqual({ name: 'dashboard' })
  })
  it('parses incident and knowledge routes', () => {
    expect(parseRoute('#incidents')).toEqual({ name: 'incidents' })
    expect(parseRoute('#incidents/new')).toEqual({ name: 'incident-new' })
    expect(parseRoute('#incidents/abc')).toEqual({ name: 'incident', id: 'abc' })
    expect(parseRoute('#knowledge/doc-1')).toEqual({ name: 'document', id: 'doc-1' })
    expect(sectionOf(parseRoute('#knowledge/doc-1'))).toBe('knowledge')
  })
  it('rejects unknown and malformed routes', () => {
    expect(parseRoute('#main-content')).toEqual({ name: 'not-found' })
    expect(parseRoute('#incidents/a/b')).toEqual({ name: 'not-found' })
    expect(parseRoute('#search/x')).toEqual({ name: 'not-found' })
  })
})

describe('formatDuration', () => {
  it('formats minutes, hours and days compactly', () => {
    expect(formatDuration(45)).toBe('45m')
    expect(formatDuration(90)).toBe('1h 30m')
    expect(formatDuration(120)).toBe('2h')
    expect(formatDuration(3000)).toBe('2d 2h')
  })
})
