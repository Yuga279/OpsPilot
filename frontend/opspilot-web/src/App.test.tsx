import '@testing-library/jest-dom/vitest'
import { render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import App from './App'

describe('OpsPilot shell', () => {
  it('shows development sign-in for an unauthenticated user', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue({
      ok: false,
      status: 401,
    }))

    render(<App />)

    expect(await screen.findByText('Choose a seeded user.')).toBeInTheDocument()
  })
})
