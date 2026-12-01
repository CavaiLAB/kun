import { expect, test } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';

test('读者可以从首页打开快速开始并获取同一页的 Markdown', async ({ page, request }) => {
  await page.goto('index.html');
  await expect(page.getByRole('heading', { level: 1 })).toBeVisible();
  await page.locator('main a[href$="/getting-started.html"]').first().click();
  await expect(page).toHaveURL(/\/getting-started\.html$/);
  await expect(page.locator('main')).toContainText('Kun.Core');
  const response = await request.get('getting-started.md');
  expect(response.ok()).toBe(true);
  expect(await response.text()).toContain('Kun.Core');
});

test('保留入门指南书签，其余旧文档返回 404', async ({ page, request }) => {
  for (const path of ['sdk/kun/getting-started.html', 'start/guides/']) {
    await page.goto(path);
    await expect(page).toHaveURL(/\/getting-started\.html$/);
  }
  for (const path of ['design/ops/staging-first-deploy.html', 'components/qian/index.html', 'ops/index.md']) {
    expect((await request.get(path)).status()).toBe(404);
  }
});

test('首页与使用指南可以离线阅读，无外站资源依赖', async ({ page, baseURL }) => {
  const origin = new URL(baseURL!).origin;
  const externalRequests: string[] = [];
  await page.route('**/*', async route => {
    if (new URL(route.request().url()).origin === origin) return route.continue();
    externalRequests.push(route.request().url());
    await route.abort();
  });
  for (const file of ['index.html', 'getting-started.html']) {
    await page.goto(file);
    await expect(page.getByRole('heading', { level: 1 })).toBeVisible();
  }
  expect(externalRequests).toEqual([]);
});

test('站内搜索能用中文找到公开指南', async ({ page }) => {
  await page.goto('index.html');
  await page.locator('button.rp-search-button').click();
  await page.getByRole('textbox', { name: 'SearchPanelInput' }).fill('处理程序');
  await expect(page.locator('.rp-suggest-item').first()).toBeVisible();
  await expect(page.locator('.rp-suggest-item').filter({ hasText: '处理程序' }).first()).toBeVisible();
});

test('从首页进入 Agent 指南，能打开工具说明并取得离线快照', async ({ page, request }) => {
  await page.goto('index.html');
  await page.locator('a[href$="/for-agents.html"]:visible').first().click();
  await expect(page.getByText('AI', { exact: true }).first()).toBeVisible();
  for (const name of ['design', 'llms', 'cli', 'mcp']) {
    const link = page.locator(`main a[href$="/${name}.html"]`).first();
    await expect(link).toBeVisible();
  }
  await page.locator('main a[href$="/mcp.html"]').first().click();
  await expect(page.locator('main')).toContainText('read_guide');
  await page.locator('main a[href$="/cli.html"]').first().click();
  const download = page.locator('main a[download="kun-docs.py"]');
  await expect(download).toBeVisible();
  const tool = await request.get(await download.evaluate(link => (link as HTMLAnchorElement).href));
  expect(tool.ok()).toBe(true);
  expect(await tool.text()).toContain('GUIDE = json.loads(');
});

test('指南提供具名链接、按钮和文档语言', async ({ page }) => {
  await page.goto('getting-started.html');
  const appearance = page.getByRole('button', { name: '切换主题' }).first();
  await expect(appearance.locator('svg:visible')).toHaveCount(1);
  await appearance.click();
  await expect(page.locator('html')).toHaveClass(/\bdark\b/);
  await expect(appearance.locator('svg:visible')).toHaveCount(1);
  const audit = await new AxeBuilder({ page })
    .withRules(['html-has-lang', 'document-title', 'link-name', 'button-name'])
    .analyze();
  expect(audit.violations).toEqual([]);
});
