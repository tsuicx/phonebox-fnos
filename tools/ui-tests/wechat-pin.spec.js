// The Official Account widget leads with the most-read article of the past week unless its own settings switch that
// off, in which case the list keeps the publish order the agent sent.
const { test, expect } = require('@playwright/test');

async function show(page, options) {
  await page.addInitScript((options) => {
    localStorage.setItem('pb-demo-config', JSON.stringify({
      display: { language: 'en' }, night: { enabled: false }, rules: [], shortcuts: [],
      pages: [{ id: 'wx', title: 'Account', widgets: [{ id: 'wx1', type: 'wechatmp', x: 0, y: 0, w: 8, h: 6, options }] }],
    }));
  }, options);
  await page.goto('/panel/');
  await expect(page.locator('.w-wechatmp .wx-row').first()).toBeVisible();
}

// The demo answers six articles, newest first; the hottest read of the past week is the four-day-old one (2,051).
const titles = (page) => page.locator('.w-wechatmp .wx-row-title');

test('the most-read article of the week leads the list', async ({ page }) => {
  await show(page, { mode: 'articles', count: 3, pin: true });
  await expect(titles(page)).toHaveCount(3);
  await expect(titles(page).first()).toContainText('Pinned');
  await expect(titles(page).first()).toContainText('A map of 3,100 counties');
  // the rest keeps its newest-first order behind the lead
  await expect(titles(page).nth(1)).toContainText('Just published this morning');
  await expect(titles(page).nth(1)).not.toContainText('Pinned');
});

test('switching the pin off keeps the publish order', async ({ page }) => {
  await show(page, { mode: 'articles', count: 3, pin: false });
  await expect(titles(page)).toHaveCount(3);
  await expect(titles(page).first()).toContainText('Just published this morning');
  await expect(page.locator('.w-wechatmp .wx-row-title', { hasText: 'Pinned' })).toHaveCount(0);
  // the hottest one is still in the list, just where it was published
  await expect(titles(page)).toContainText(['Just published this morning', 'Notes from a week of desk setup', 'What the battery data showed']);
});
