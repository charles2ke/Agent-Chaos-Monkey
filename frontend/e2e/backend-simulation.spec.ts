import { expect, test } from '@playwright/test'
import { goToTab } from '../e2e-support/nav'
import { simulateLab } from '../src/labSimulation'
import { defaultDefinition } from '../src/lab'
import type { ExperimentDefinition } from '../src/lab'

test('simulation defaults to offline and uses the backend only when selected', async ({ page }) => {
  await page.goto('/')
  await goToTab(page, 'Laboratory')

  const requests: { definition: ExperimentDefinition }[] = []
  let rejectNext = false
  await page.route('**/api/lab/run', async route => {
    requests.push(route.request().postDataJSON() as { definition: ExperimentDefinition })
    if (rejectNext) return route.fulfill({ status: 503, json: { error: 'Backend unavailable' } })
    return route.fulfill({ json: simulateLab(requests.at(-1)!.definition) })
  })

  await page.getByLabel('Import suite', { exact: true }).setInputFiles({
    name: 'suite.json', mimeType: 'application/json',
    buffer: Buffer.from(JSON.stringify({ schemaVersion: 1, tests: [{ id: 'imported-sim', name: 'Imported simulation', definition: defaultDefinition }] })),
  })
  const saved = page.getByRole('region', { name: 'Saved regression tests' })
  await expect(saved.getByRole('button', { name: 'Rerun test', exact: true })).toBeVisible()
  await saved.getByRole('button', { name: 'Rerun test', exact: true }).click()
  await expect(page.getByRole('region', { name: 'Evidence report' })).toBeVisible()
  expect(requests).toHaveLength(0)

  await page.getByText('Agent connection & live boundary', { exact: true }).click()
  await page.getByLabel('Run simulations on backend').check()
  await saved.getByRole('button', { name: 'Rerun test', exact: true }).click()
  await expect(page.getByRole('region', { name: 'Evidence report' })).toBeVisible()
  expect(requests).toHaveLength(1)
  expect(requests[0].definition.transport).toBe('simulation')

  rejectNext = true
  await saved.getByRole('button', { name: 'Rerun test', exact: true }).click()
  await expect(page.getByRole('alert')).toContainText('HTTP 503')
  expect(requests).toHaveLength(2)
  await expect(page.getByRole('region', { name: 'Evidence report' })).toHaveCount(0)
})
