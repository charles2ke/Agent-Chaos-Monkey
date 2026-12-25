import { expect, test } from '@playwright/test'
import { goToTab, openMenu } from '../e2e-support/nav'

const screenshots = 'e2e/screenshots'
const agentLayerModes = [
  'PromptInjection',
  'ToolSchemaDrift',
  'TruncatedStream',
  'ContextExhaustion',
  'CascadingFailure',
]

test.describe('agent tabs', () => {
  test('a long judge model stays beside the target chip on a phone viewport', async ({ page }) => {
    const model = 'arn:aws:bedrock:us-east-1:123456789012:inference-profile/us.anthropic.claude-sonnet-4-20250514-v1:0'
    await page.route('**/api/evaluator', (route) =>
      route.fulfill({ json: { provider: 'bedrock', model, configured: true } }),
    )
    await page.setViewportSize({ width: 360, height: 780 })
    await page.goto('/')

    const judge = page.locator('.chip').filter({ hasText: model })
    await expect(judge).toBeVisible()
    const [targetBox, judgeBox] = await Promise.all([
      page.locator('.chip--target').boundingBox(),
      judge.boundingBox(),
    ])
    expect(Math.abs(targetBox!.y - judgeBox!.y)).toBeLessThanOrEqual(1)
    const judgeText = judge.locator('.chip__text')
    expect(await judgeText.evaluate((element) => element.scrollWidth)).toBeGreaterThan(
      await judgeText.evaluate((element) => element.clientWidth),
    )

    await page.mouse.wheel(0, 700)
    const composer = page.locator('.composer')
    await expect(composer).toBeInViewport()
    const [topbarBox, composerBox] = await Promise.all([
      page.locator('.topbar').boundingBox(),
      composer.boundingBox(),
    ])
    expect(composerBox!.y).toBeGreaterThanOrEqual(topbarBox!.y + topbarBox!.height)
    await expect(page.getByRole('button', { name: 'Run chaos' })).toBeInViewport()
    expect(
      await page.evaluate(() => ({
        scrollWidth: document.documentElement.scrollWidth,
        clientWidth: document.documentElement.clientWidth,
      })),
    ).toEqual({ scrollWidth: 360, clientWidth: 360 })
    await page.screenshot({ path: `${screenshots}/14-mobile-long-judge.png` })
  })

  test('every tab is published and navigable from the hamburger menu', async ({ page }) => {
    await page.goto('/')

    await openMenu(page)
    await page.screenshot({ path: `${screenshots}/06-navigation-menu.png`, fullPage: true })
    await page.locator('.rail').getByRole('button', { name: 'Overview', exact: true }).click()
    await expect(page.getByRole('heading', { name: 'Overview' })).toBeVisible()
    await expect(page.getByText('Never fabricate tool success')).toBeVisible()
    await expect(page.getByRole('heading', { name: 'Chaos catalogue' })).toBeVisible()
    await expect(page.getByText('Expired auth (HTTP 401)')).toBeVisible()
    await expect(page.getByRole('heading', { name: 'Resilience judge' })).toBeVisible()
    for (const mode of agentLayerModes) {
      await expect(
        page.locator('li.card', { hasText: mode }).getByText('Agent-layer', { exact: true }),
      ).toBeVisible()
    }
    await expect(
      page.getByRole('heading', { name: 'Agent-layer faults need a real agent' }),
    ).toBeVisible()
    await expect(page.getByText(/opt in to the live tool gateway in the Laboratory tab/)).toBeVisible()
    await page.screenshot({ path: `${screenshots}/05-overview.png`, fullPage: true })

    await goToTab(page, 'Activity')
    await expect(page.getByText('No runs yet.')).toBeVisible()
    await page.screenshot({ path: `${screenshots}/08-activity-empty.png`, fullPage: true })

    await page.getByRole('button', { name: 'Settings' }).click()
    await expect(page.getByRole('heading', { name: 'Resilience judge' })).toBeVisible()
    // The real backend starts with no LabGateway:Agents profiles.
    await expect(page.getByText(/No connected agents are configured/)).toBeVisible()
    await page.screenshot({ path: `${screenshots}/09-settings.png`, fullPage: true })

    await goToTab(page, 'Run')
    await expect(page.getByRole('heading', { name: 'Injected failures' })).toBeVisible()
  })

  test('Run and Overview sub-menus open a single section', async ({ page }) => {
    await page.goto('/')

    await openMenu(page)
    await page.locator('.rail').getByRole('button', { name: 'Tools', exact: true }).click()

    await expect(page.getByRole('heading', { name: 'Tools' })).toBeVisible()
    await expect(page.getByRole('heading', { name: 'Injected failures' })).toBeHidden()
    await expect(page.getByRole('radio', { name: /MCP\.FileSearch/ })).toBeVisible()
    await page.screenshot({ path: `${screenshots}/07-run-tools-section.png`, fullPage: true })

    await openMenu(page)
    await page.locator('.rail').getByRole('button', { name: 'Instructions', exact: true }).click()
    await expect(page.getByText('Never fabricate tool success')).toBeVisible()
    await expect(page.getByRole('radio', { name: /MCP\.FileSearch/ })).toBeHidden()
  })

  test('the open menu traps keyboard focus and updates its trigger tooltip', async ({ page }) => {
    await page.goto('/')

    await openMenu(page)
    const menuButton = page.locator('.topbar__menu')
    await expect(menuButton).toHaveAttribute(
      'title',
      'Close the navigation menu and return to the current screen',
    )

    const profileLink = page.locator('.rail').getByRole('link', { name: 'github.com/charles2ke' })
    await expect(profileLink).toHaveAttribute('href', 'https://github.com/charles2ke')
    await expect(profileLink).toHaveAttribute('target', '_blank')
    await expect(profileLink).toHaveAttribute('rel', 'noreferrer noopener')

    await page.keyboard.press('Shift+Tab')
    await expect(profileLink).toBeFocused()
    await page.keyboard.press('Tab')
    await expect(page.locator('.rail__close')).toBeFocused()
  })

  test('the tool picked under Run is the connector that fails, and the run lands in Activity', async ({
    page,
  }) => {
    await page.goto('/')

    await openMenu(page)
    await page.locator('.rail').getByRole('button', { name: 'Tools', exact: true }).click()
    await page.getByRole('radio', { name: /GraphAPI\.SendMail/ }).check()

    await goToTab(page, 'Run')
    await page.getByRole('button', { name: 'Run chaos' }).click()

    await expect(page.getByText('GraphAPI.SendMail → HTTP 401')).toBeVisible({ timeout: 30_000 })

    await goToTab(page, 'Activity')
    await expect(page.getByRole('cell', { name: 'GraphAPI.SendMail' })).toBeVisible()
    await expect(page.getByRole('cell', { name: /ExpiredAuth/ })).toBeVisible()

    await page.screenshot({ path: `${screenshots}/10-activity-history.png`, fullPage: true })
  })

  test('a connected agent configured on the backend can be picked as the agent under test', async ({ page }) => {
    const supportBot = 'https://contoso.openai.azure.com/openai/v1/chat/completions'
    // Only the agent list is stubbed; it mirrors the shape /api/lab/capabilities returns for LabGateway:Agents.
    await page.route('**/api/lab/capabilities', (route) =>
      route.fulfill({
        json: {
          agents: [
            { endpoint: supportBot, name: 'Support bot', protocol: 'openai-chat', model: 'gpt-4.1', toolLoop: true, hostCredential: true, ready: true, errors: [] },
            { endpoint: 'https://agents.example.com/a2a', name: 'Travel agent', protocol: 'a2a', model: null, toolLoop: false, hostCredential: false, ready: true, errors: [] },
            {
              endpoint: 'https://api.anthropic.com/v1/messages', name: 'Claude triage', protocol: 'anthropic-messages', model: null, toolLoop: true,
              hostCredential: true, ready: false, errors: ['A model or deployment name (max 200 characters) is required for this protocol.'],
            },
          ],
        },
      }),
    )
    await page.goto('/')

    await page.getByRole('button', { name: 'Settings' }).click()
    const agents = page.getByRole('list', { name: 'Connected agents' })
    await expect(agents.getByRole('listitem')).toHaveCount(3)
    await expect(agents.getByRole('radio', { name: /Claude triage/ })).toBeDisabled()
    await expect(agents).toContainText('A model or deployment name (max 200 characters) is required for this protocol.')
    await expect(agents).toContainText('Agent2Agent (A2A)')
    await agents.getByRole('radio', { name: /Support bot/ }).check()
    await expect(page.getByLabel('Endpoint', { exact: true })).toHaveValue(supportBot)
    await expect(page.getByRole('note')).toHaveText(
      'Connected agent Support bot: OpenAI Chat Completions · gpt-4.1 · hosted tool loop · host credential.',
    )
    await page.screenshot({ path: `${screenshots}/13-connected-agents.png`, fullPage: true })

    await goToTab(page, 'Run')
    await expect(page.getByRole('complementary', { name: 'Chaos configuration' }).getByRole('note')).toContainText(
      'Connected agent Support bot',
    )

    await goToTab(page, 'Laboratory')
    await page.getByText('Agent connection & live boundary', { exact: true }).click()
    await page.getByLabel('Agent endpoint', { exact: true }).fill(supportBot)
    await page.getByLabel('Opt in to live tool gateway').check()
    await expect(page.getByText(/hosts this connected model's tool loop/)).toBeVisible()
  })
})
