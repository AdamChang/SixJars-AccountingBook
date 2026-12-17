import { expect, test } from '@playwright/test';
import { BOOK, BOOK_ID, mockApi } from './fixtures';

// 用真實瀏覽器確認 settings 的 lazy 路由能載入，▲ 送出的 PUT 帶 XSRF header 與整組順序；
// drag-drop 手勢不在這裡測（元件層級已測，且與 ▲▼ 走同一條路徑，spec §8）
test('settings_reorders_account_with_up_button', async ({ page }) => {
  const bank = { ...BOOK.accounts[0], id: 'acc-bank', name: '銀行', type: 'Bank', countsAsAvailableCash: false, sortOrder: 1 };
  await mockApi(page, { book: route => route.fulfill({ json: { ...BOOK, accounts: [...BOOK.accounts, bank] } }) });
  const bodies: unknown[] = [];
  const tokens: (string | undefined)[] = [];
  await page.route(`**/api/books/${BOOK_ID}/accounts/order`, async route => {
    bodies.push(route.request().postDataJSON());
    tokens.push(route.request().headers()['x-xsrf-token']);
    await route.fulfill({ status: 204 });
  });

  await page.goto(`/books/${BOOK_ID}/settings`);
  await page.getByRole('tab', { name: '帳戶', exact: true }).click();
  await page.getByRole('button', { name: '銀行 上移' }).click();

  await expect.poll(() => bodies.length).toBe(1);
  expect(bodies[0]).toEqual({ ids: ['acc-bank', 'acc-cash'] });
  expect(tokens[0]).toBe('e2e-token');
});

// 月份欄位只填一半時 value 是空字串，要靠瀏覽器的 badInput 才擋得住，jsdom 測不到
test('export_month_range_updates_links_and_blocks_partial_month', async ({ page }) => {
  await mockApi(page, {});
  await page.goto(`/books/${BOOK_ID}/settings?tab=data`);
  const csv = page.locator('a', { hasText: '交易明細 CSV' });
  await expect(csv).toHaveAttribute('href', `/api/books/${BOOK_ID}/export/transactions.csv`);

  await page.getByLabel('起始月份').fill('2026-01');
  await page.getByLabel('結束月份').fill('2026-03');
  await expect(csv).toHaveAttribute('href', `/api/books/${BOOK_ID}/export/transactions.csv?fromMonth=202601&toMonth=202603`);

  await page.getByLabel('起始月份').fill('');
  await page.getByLabel('起始月份').focus();
  await page.keyboard.type('2026');
  await page.getByLabel('結束月份').focus();
  await expect(page.getByRole('alert')).toHaveText('請填寫完整的年月，例如 2026-05');
  await expect(csv).not.toHaveAttribute('href');
});
