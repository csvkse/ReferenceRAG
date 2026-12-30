// From wwwroot: python3 -m http.server 18979 --bind 127.0.0.1
// Then: node tests/e2e-mobile-routes.mjs (playwright-core and Chromium required).
import { chromium } from 'playwright-core';

async function audit(page, width) {
  const base = 'http://127.0.0.1:18979';
  await page.setViewportSize({ width, height: width === 1440 ? 900 : width === 768 ? 1024 : width * 2 });
  await page.route(base + '/api/**', route => route.fulfill({
    json: route.request().url().includes('/workflows/profile')
      ? { id: 'test', global: true, read: true } : []
  }));
  await page.goto(base);
  await page.waitForURL('**/dashboard');
  const paths = await page.evaluate(() => document.querySelector('#app').__vue_app__
    .config.globalProperties.$router.getRoutes().map(r => r.path)
    .filter(path => path !== '/' && path !== '/login'));
  const expected = await page.evaluate(async () => {
    const { pages } = await import('/app/navigation/registry.js');
    return pages.map(item => '/' + item.path);
  });
  const missing = expected.filter(path => !paths.includes(path));
  const extra = paths.filter(path => !expected.includes(path));
  if (!paths.length || missing.length || extra.length) {
    throw Error(JSON.stringify({ missing, extra }));
  }
  const failures = [];
  for (const path of paths) {
    await page.evaluate(async target => {
      const router = document.querySelector('#app').__vue_app__.config.globalProperties.$router;
      await router.push(target);
      if (router.currentRoute.value.path !== target) throw Error('Redirected from ' + target);
    }, path);
    await page.waitForTimeout(350); // Wait for pane transitions before measuring.
    const clipped = await page.evaluate(() => {
      const nodes = document.querySelectorAll('.n-layout-scroll-container,.n-tabs-pane-wrapper');
      return [document.documentElement, ...nodes].filter(el =>
        el.clientWidth && el.scrollWidth > el.clientWidth + 1 &&
        (el === document.documentElement || ['hidden', 'clip'].includes(getComputedStyle(el).overflowX))
      ).map(el => [el.className, el.clientWidth, el.scrollWidth]);
    });
    if (clipped.length) failures.push({ path, clipped });
    if (path === '/models') {
      const tabs = page.locator('.models-page .n-tabs-tab').filter({ hasText: /\S/ });
      for (const i of [1, 2, 3, 4, 0]) {
        const tab = tabs.nth(i);
        await tab.click({ timeout: 2500 });
        if (!await tab.evaluate(el => el.classList.contains('n-tabs-tab--active'))) {
          failures.push({ path, inactive: i });
        }
      }
    }
  }
  return { width, routes: paths.length, failures };
}

const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH });
try {
  for (const width of [320, 390, 768, 1440]) {
    const page = await browser.newPage();
    const result = await audit(page, width);
    console.log(JSON.stringify(result));
    if (result.failures.length) process.exitCode = 1;
    await page.close();
  }
} finally {
  await browser.close();
}
