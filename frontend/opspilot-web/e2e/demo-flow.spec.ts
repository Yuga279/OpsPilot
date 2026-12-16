import { expect, test, type Page } from '@playwright/test'

// The Phase 6 smoke test of the demo flow (ADR 0015). It runs against the end-to-end stack, where the Agent Runtime
// uses its deterministic test model, so the investigation always proposes rolling back payment-api.
const INCIDENT = 'Payment API checkout failures and high latency'

async function signInAs(page: Page, role: 'Engineer' | 'Approver') {
  await page.goto('/')
  const signOut = page.getByRole('button', { name: 'Sign out' })
  const signIn = page.getByRole('button', { name: `Continue as ${role}` })
  // The session is restored asynchronously: wait until the page settles on one state before acting on it.
  await expect(signOut.or(signIn)).toBeVisible()
  if (await signOut.isVisible()) await signOut.click()
  await signIn.click()
  await expect(page.getByRole('button', { name: 'Sign out' })).toBeVisible()
}

test('an engineer investigates, an approver approves the rollback, recovery is verified and a report is produced', async ({ page }) => {
  await signInAs(page, 'Engineer')

  await page.goto('/#incidents')
  await page.getByRole('link', { name: new RegExp(INCIDENT) }).first().click()
  await expect(page).toHaveURL(/#incidents\/[0-9a-f-]{36}$/)
  const incidentUrl = page.url()

  await page.getByRole('button', { name: /Start (new )?investigation/ }).click()
  const proposal = page.getByRole('article', { name: 'Proposed remediation' })
  await expect(proposal).toBeVisible({ timeout: 120_000 })
  await expect(proposal).toContainText(/RollbackDeployment|Roll back/i)
  await expect(proposal).toContainText('payment-api')

  const request = page.getByRole('form', { name: 'Request remediation' })
  await request.getByLabel('Justification (optional)').fill('E2E smoke: roll back the faulty Payment API release.')
  await request.getByRole('button', { name: 'Request remediation' }).click()
  const openApproval = page.getByRole('link', { name: 'Open approval' })
  await expect(openApproval).toBeVisible()
  const approvalHref = await openApproval.getAttribute('href')
  expect(approvalHref).toMatch(/#approvals\/[0-9a-f-]{36}$/)

  // Separation of duties: a different user, with the Approver role, decides.
  await signInAs(page, 'Approver')
  await page.goto(`/${approvalHref}`)
  await page.getByLabel('Comment (required to approve)').fill('Approved for the E2E smoke test.')
  await page.getByRole('button', { name: 'Approve' }).click()
  await expect(page.getByRole('status')).toContainText('Decision recorded')

  await page.goto(incidentUrl)
  const action = page.getByRole('region', { name: 'Action and verification' })
  await expect(action).toContainText('The service recovered.', { timeout: 120_000 })
  // The investigation's Progress panel follows the same remediation, without a reload.
  await expect(page.locator('[data-step="AWAIT_APPROVAL"]')).toContainText('Approved')
  await expect(page.locator('[data-step="EXECUTE_ACTION"]')).toContainText('Succeeded')
  await expect(page.locator('[data-step="VERIFY_RECOVERY"]')).toContainText('Recovered')
  await expect(page.locator('[data-step="GENERATE_REPORT"]')).toContainText('Ready', { timeout: 60_000 })

  await page.goto(`${incidentUrl}/report`)
  await expect(page.getByRole('heading', { name: 'Incident report' })).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Facts' })).toBeVisible({ timeout: 120_000 })
  await expect(page.getByRole('button', { name: 'Download Markdown' })).toBeVisible()
})
