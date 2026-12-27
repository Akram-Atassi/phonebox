const { test, expect } = require('@playwright/test');

// ↻ on a Claude card (#1121): only where the numbers are old or the card shows an error. It asks the agent to read again
// and never turns the page of the grid it sits in.
const MIN = 60_000;
const card = (id, over = {}) => ({ id, name: id, plan: 'Max 5x', updatedAt: Date.now() - MIN, extra: '', error: null, source: 'local',
  limits: [{ label: '5-hour session', percent: 34, resetsAt: Date.now() + 2 * 3600_000, windowSec: 18000, severity: 'normal' }], ...over });
const EXPIRED = 'Token expired; it will refresh when the Claude Code CLI runs';

async function load(page, providers, { options = {}, w = 12, h = 6 } = {}) {
  await page.setViewportSize({ width: 780, height: 360 });
  await page.goto('/panel/style.css');
  await page.evaluate((widget) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [], display: { idleReturnSec: 0 },
      pages: [{ id: 'q', title: 'Quotas', widgets: [widget] }] }));
  }, { id: 'q1', type: 'quotas', x: 0, y: 0, w, h, options: { providers: ['claude', 'codex'], rotate: false, pageSize: 0, ...options } });
  await page.goto('/panel/');
  await page.evaluate(async (list) => {
    const { D, emit } = await import('/panel/main.js');
    // the demo answers inside the page: the test answers the quotas, and holds a refresh until window.answer(cards)
    const demo = window.fetch;
    window.refreshes = [];
    window.fetch = (url, opts) => {
      const path = String(url);
      if (path.endsWith('/api/quotas/refresh')) {
        window.refreshes.push(opts?.method);
        return new Promise((ok, fail) => { window.answer = (next) => next ? ok(Response.json({ providers: next })) : fail(new Error('offline')); });
      }
      return path.includes('/api/quotas') ? Promise.resolve(Response.json({ providers: list })) : demo(url, opts);
    };
    D.quotas = { providers: list };
    emit('quotas');
  }, providers);
}

const button = (page) => page.locator('.q-refresh');

test('only a Claude card that is old or shows an error has the button', async ({ page }) => {
  await load(page, [card('claude'), card('codex', { error: 'failed', updatedAt: Date.now() - 60 * MIN })]);
  await expect(page.locator('.q-card')).toHaveCount(2);
  await expect(button(page)).toHaveCount(0);

  await load(page, [card('claude', { updatedAt: Date.now() - 6 * MIN }), card('codex')]);
  await expect(button(page)).toHaveCount(1);
  await expect(button(page)).toHaveAccessibleName('Refresh');

  await load(page, [card('claude', { error: EXPIRED }), card('claude@work', { limits: [], updatedAt: null, error: EXPIRED })],
    { options: { providers: ['claude'] } });
  await expect(button(page)).toHaveCount(2);
  // at the end of the header, with an age before it or without one
  for (const head of await page.locator('.q-head').all()) {
    const [h, b] = [await head.boundingBox(), await head.locator('.q-refresh').boundingBox()];
    expect(Math.abs(h.x + h.width - b.x - b.width)).toBeLessThan(1.5);
  }

  // a card CodexBar reads: the agent's Claude read would not change it
  await load(page, [card('claude', { error: 'CodexBar refresh failed', source: 'codexbar' })]);
  await expect(page.locator('.q-card')).toHaveCount(1);
  await expect(button(page)).toHaveCount(0);
});

test('a tap asks once, spins until the answer and then goes', async ({ page }) => {
  await load(page, [card('claude', { error: EXPIRED })]);
  await button(page).click();
  await expect(button(page)).toHaveClass(/busy/);
  await expect(button(page)).toBeDisabled();
  await button(page).dispatchEvent('click');
  expect(await page.evaluate(() => window.refreshes)).toEqual(['POST']);
  await page.evaluate((c) => window.answer([c]), card('claude', { updatedAt: Date.now() }));
  await expect(button(page)).toHaveCount(0);
  await expect(page.locator('.q-err')).toHaveCount(0);
});

test('an answer that was asked for before the refresh does not undo it', async ({ page }) => {
  await load(page, [card('claude', { error: EXPIRED })]);
  await page.evaluate(async (old) => {
    const { loadQuotas } = await import('/panel/main.js');
    const answers = window.fetch;
    window.fetch = (url, opts) => String(url).includes('/api/quotas?')
      ? new Promise((ok) => { window.late = () => ok(Response.json({ providers: old })); }) : answers(url, opts);
    window.read = loadQuotas();
  }, [card('claude', { error: EXPIRED })]);
  await button(page).click();
  await page.evaluate((c) => window.answer([c]), card('claude', { updatedAt: Date.now() }));
  await expect(button(page)).toHaveCount(0);
  await page.evaluate(async () => { window.late(); await window.read; });
  await expect(page.locator('.q-err')).toHaveCount(0);
  await expect(button(page)).toHaveCount(0);
});

test('a refresh that fails keeps the card and gives the button back', async ({ page }) => {
  await load(page, [card('claude', { error: EXPIRED })]);
  await button(page).click();
  await expect(button(page)).toBeDisabled();
  await page.evaluate(() => window.answer(null));
  await expect(button(page)).toBeEnabled();
  await expect(button(page)).not.toHaveClass(/busy/);
  await expect(page.locator('.q-err')).toHaveText(EXPIRED);
});

test('on the smallest tile the button refreshes and does not turn the page', async ({ page }) => {
  await load(page, [card('claude', { error: EXPIRED }), card('codex')], { w: 2, h: 2 });
  await expect(page.locator('.q-name')).toHaveText('claude');
  // inside the card and clear of the page dots
  const [b, c, d] = await Promise.all(['.q-refresh', '.q-card', '.q-dots'].map((s) => page.locator(s).boundingBox()));
  expect(b.x).toBeGreaterThanOrEqual(c.x);
  expect(b.x + b.width).toBeLessThanOrEqual(d.x);
  await button(page).click();
  await expect(button(page)).toBeDisabled();
  await button(page).locator('span').click({ force: true }); // a second tap on the spinning button
  await expect(page.locator('.q-name')).toHaveText('claude');
  await page.locator('.q-rings').click(); // the rest of the card still turns the page
  await expect(page.locator('.q-name')).toHaveText('codex');
  expect(await page.evaluate(() => window.refreshes.length)).toBe(1);
});
