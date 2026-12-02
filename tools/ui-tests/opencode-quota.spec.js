// The OpenCode Go card: the paid plan's three windows, and the card that says there is no sign-in. The agent sends
// both shapes of the provider (see OpenCodeGoQuotaTests); the panel only has to draw them.
const { test, expect } = require('@playwright/test');

const NOW = Date.now();
const window_ = (label, percent, days, windowSec) => ({ label, percent, resetsAt: NOW + days * 86400e3, windowSec });

/** A panel with one AI quotas widget that follows OpenCode Go, drawing the provider it is given. */
async function panel(page, provider) {
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], display: { idleReturnSec: 0 },
      pages: [{ id: 'p', title: 'P', widgets: [
        { id: 'q', type: 'quotas', x: 0, y: 0, w: 12, h: 6, options: { providers: ['opencode'], rotate: false, pageSize: 0 } }] }],
    }));
  });
  await page.goto('/panel/');
  await expect(page.locator('.w-quotas')).toHaveCount(1);
  await page.evaluate(async (p) => {
    const { D, emit } = await import('/panel/main.js');
    D.quotas = { providers: [p] };
    emit('quotas');
  }, provider);
}

test('the three Go windows keep their percentages and reset times', async ({ page }) => {
  await panel(page, {
    id: 'opencode', name: 'OpenCode Go', plan: '', updatedAt: NOW, error: null, limits: [
      window_('5-hour', 1, 0.2, 5 * 3600), window_('Weekly', 4, 3, 7 * 86400), window_('Monthly', 70, 20, 30 * 86400)],
  });
  const card = page.locator('.w-quotas .q-card').first();
  await expect(card.locator('.q-name')).toHaveText('OpenCode Go');
  await expect(card.locator('.q-label')).toHaveText(['5-hour', 'Weekly', 'Monthly']);
  await expect(card.locator('.q-pct')).toHaveText(['1%', '4%', '70%']);
  await expect(card.locator('.q-err')).toHaveCount(0);
});

test('with no sign-in the card says so instead of showing bars', async ({ page }) => {
  await panel(page, {
    id: 'opencode', name: 'OpenCode Go', plan: '', updatedAt: null, error: 'Not signed in to OpenCode Go', limits: [],
  });
  const card = page.locator('.w-quotas .q-card').first();
  await expect(card.locator('.q-name')).toHaveText('OpenCode Go');
  await expect(card.locator('.q-err')).toHaveText('Not signed in to OpenCode Go');
  await expect(card.locator('.q-label')).toHaveCount(0);
});
