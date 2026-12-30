import { Page, expect, test } from '@playwright/test';
import { BOOK, BOOK_ID, mockApi } from './fixtures';

// Sharp AQUOS R9 直式（1080×2340）：CSS 寬度依系統「顯示大小」約為 360–411px
const WIDTHS = [360, 393, 411];

async function openPhone(page: Page, width: number, query = '') {
  await page.setViewportSize({ width, height: 780 });
  await page.goto(`/books/${BOOK_ID}/transactions?month=202601${query}`);
  await expect(page.getByRole('combobox', { name: '標籤篩選' })).toBeVisible();
}

const box = async (page: Page, selector: string) => (await page.locator(selector).boundingBox())!;

for (const width of WIDTHS) {
  test(`logout_stays_top_right_apart_from_tabs_at_${width}`, async ({ page }) => {
    // 名稱再長也只能截斷，不能把登出擠到下一列
    const name = '我們家的長期共同生活記帳本二〇二六年版';
    await mockApi(page, { book: route => route.fulfill({ json: { ...BOOK, name } }) });
    await openPhone(page, width);

    const logout = await box(page, '.logout');
    const nav = await box(page, '.nav');
    expect(logout.y + logout.height).toBeLessThanOrEqual(nav.y);
    expect(logout.x + logout.width).toBeGreaterThan(width - 24);
    expect(nav.height).toBeLessThan(60);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
  });

  test(`filters_share_one_row_at_${width}`, async ({ page }) => {
    await mockApi(page);
    await openPhone(page, width);
    const tops = () => page.locator('.filter-field').evaluateAll(els => els.map(el => el.getBoundingClientRect().top));

    const before = await tops();
    expect(before).toHaveLength(3);
    expect(new Set(before).size).toBe(1);

    await page.getByRole('combobox', { name: '分類篩選' }).click();
    await page.getByRole('option', { name: '飲食' }).click();
    await expect(page.getByRole('button', { name: '清除篩選' })).toBeVisible();
    expect(await tops()).toEqual(before);   // 出現「清除篩選」不推動版面

    const next = (await page.getByRole('button', { name: '下個月' }).boundingBox())!;
    const clear = await box(page, '.clear-filters');
    expect(next.x + next.width).toBeLessThanOrEqual(clear.x);
  });
}

test('new_transaction_form_is_collapsed_on_phone_and_keeps_input', async ({ page }) => {
  await mockApi(page);
  await openPhone(page, 393);
  const toggle = page.getByRole('button', { name: '新增交易' });
  const amount = page.getByLabel('金額');
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  await expect(amount).toBeHidden();

  await toggle.click();
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  await amount.fill('120');

  await toggle.click();
  await expect(amount).toBeHidden();
  await toggle.click();
  await expect(amount).toHaveValue('120');
});

test('new_transaction_form_is_always_open_on_desktop', async ({ page }) => {
  await mockApi(page);
  await page.goto(`/books/${BOOK_ID}/transactions?month=202601`);
  await expect(page.getByLabel('金額')).toBeVisible();
  await expect(page.locator('.form-toggle')).toBeHidden();
});

test('tags_and_long_note_are_fully_visible_on_phone', async ({ page }) => {
  const note = '高鐵來回車票與計程車，含行李加價與車站停車費用';
  const base = {
    kind: 'Expense', amount: -1234567, accountId: 'acc-cash', counterAccountId: null, categoryId: 'cat-breakfast',
    planningFundId: null, loanPrincipal: null, loanInterest: null, budgetMonth: 202601, postings: [], version: 1,
  };
  await mockApi(page, {
    book: route => route.fulfill({
      json: { ...BOOK, tags: [{ id: 'tag-trip', name: '日本旅遊', color: 'Teal', sortOrder: 0, archivedAt: null }] },
    }),
    transactions: route => route.fulfill({
      json: [
        { ...base, id: 'long', date: '2026-01-20', note, tagIds: ['tag-trip'] },
        { ...base, id: 'blank', date: '2026-01-10', note: null, tagIds: [] },
      ],
    }),
  });
  await openPhone(page, 360);

  const cell = page.locator('td.mat-column-note', { hasText: note });
  await expect(cell.getByText('日本旅遊')).toBeVisible();
  expect(await cell.evaluate(el => el.scrollWidth <= el.clientWidth && el.scrollHeight <= el.clientHeight)).toBe(true);
  const row = page.locator('tr.mat-mdc-row', { hasText: note });
  const account = (await row.locator('.mat-column-account').boundingBox())!;
  const noteBox = (await cell.boundingBox())!;
  const amount = (await row.locator('td.amount').boundingBox())!;
  expect(noteBox.y).toBeGreaterThanOrEqual(account.y + account.height);
  expect(noteBox.x + noteBox.width).toBeLessThanOrEqual(amount.x);
  // 每一列都撐滿紙張，紅線才會上下對齊
  const sheetWidth = await page.locator('app-transaction-list').evaluate(el => el.clientWidth);
  expect(await page.locator('tr.mat-mdc-row').evaluateAll(els => els.map(el => el.getBoundingClientRect().width)))
    .toEqual([sheetWidth, sheetWidth]);
  // 沒有標籤與備註的列不留第三行
  await expect(page.locator('td.mat-column-note.blank')).toBeHidden();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(360);
});
