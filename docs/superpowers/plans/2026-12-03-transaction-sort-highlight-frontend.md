# 交易清單排序與存檔後高亮 前端實作計畫

> For agentic workers: REQUIRED SUB-SKILL — superpowers:test-driven-development；逐 Task 執行，每個 Task 一個 commit。

**Goal**：交易清單的日期、金額兩欄可以排序（偏好存在 `localStorage`）；存檔後高亮剛存的那一筆，那一筆不在清單裡時顯示提示。

**Architecture**：
- 排序規則是純函式 `transaction-sort.ts`，偏好由 root service `TransactionSortPreference` 保存。
- 清單用 `MatSort` 當表頭 UI，窄螢幕改用 `mat-select`，兩者都寫回同一個偏好；資料在 `rows` computed 裡自己排，不交給 `MatTableDataSource`。
- 頁面在存檔後先記住一筆「待高亮」，等清單重新載入完成，再決定要設定清單的 `highlight` input，還是顯示提示。
- 後端不改。

**Tech Stack**：Angular 22、Angular Material 22.2.1、Vitest 5（`ng test`，jsdom）。

設計文件：`docs/superpowers/specs/2026-12-03-transaction-sort-highlight-frontend-design.md`（下文的「spec 3.x」指這份文件）。

## 執行前必讀

### 環境
- 工作目錄 `F:\VibeCode\SixJars-AccountingBook\web`，分支 **`feat/transaction-sort`**（不是 master）。
- 全部測試：`npx ng test --watch=false`。
- 單一檔案：`npx ng test --watch=false --include src/app/features/transactions/transaction-list.spec.ts`。

### 基準線（2026-12-03，親自執行）
- `npx ng test --watch=false`：**Test Files 50 passed、Tests 470 passed**。
- 任何時候數字低於基準線，就是弄壞了東西。

### 絕對不要碰的檔案
- `web/dist/`、`web/test-results/`、`node_modules/`；Angular CLI 可能寫進 `angular.json` 的 analytics 設定。
- 每個 Task 都用明確路徑 `git add`，禁止 `git add .`。

### 慣例
- 註解與 commit message 用繁體中文，commit 結尾加 `Co-Authored-By` 行。
- 元件寫法照既有的：signal、`input()`、`linkedSignal`、`@if`／`@for`、`OnPush`。
- 測試資料用 `testing/book-fixture.ts` 的 `BOOK` 與 `transactionDtoFrom`；清單測試沿用 spec 檔裡的 `tx()` helper。
- 用到 `localStorage` 的 spec 都要在 `beforeEach` 呼叫 `localStorage.clear()`。同一個檔案裡的測試共用 jsdom 環境，不清掉的話，前一個測試存的值會影響下一個。
- jsdom 沒有 `Element.prototype.scrollIntoView`，測試要自己補上 stub，結束後刪掉。
- TDD 順序：先寫測試 → 確認失敗、而且失敗原因正確 → 最小實作 → 單一檔案測試 → 全部測試 → commit。

## 檔案結構

### 新增
| 檔案 | 責任 |
|---|---|
| `src/app/features/transactions/transaction-sort.ts`、`.spec.ts` | 排序型別、`sortTransactions`、`parseSort`、`serializeSort`、`DEFAULT_SORT` |
| `src/app/features/transactions/transaction-sort-preference.ts`、`.spec.ts` | 用 `localStorage` 保存排序偏好的 root service |

### 修改
| 檔案 | 改動 |
|---|---|
| `features/transactions/transaction-list.{ts,html,scss,spec.ts}` | `matSort` 表頭、窄螢幕排序選單、依偏好排序、`highlight` input、捲動 |
| `features/transactions/edit-transaction-dialog.{ts,spec.ts}` | 存檔時用 `TransactionDto` 關閉對話框 |
| `features/transactions/transactions.page.{ts,html,spec.ts}` | 待高亮的處理、提示訊息、把 `highlight` 傳給清單 |

### Task 相依順序
```
T1 (排序純函式) ─▶ T2 (偏好 service) ─▶ T3 (清單排序) ─▶ T4 (清單高亮) ─┐
T5 (對話框回傳 dto，獨立) ────────────────────────────────────────────┴─▶ T6 (頁面接線)
```
- T3、T4 都改清單的同一組檔案，必須依序做。
- T5 可以和 T1–T4 並行。
- 段落切點（usage-safe checkpoint）：**T2 之後**、**T4 之後**、**T6 之後**。

## 事實查核（2026-12-03）
| 引用 | 存在？ | 證據 | 修正 |
|---|---|---|---|
| `MatSort` 輸入 `matSortActive`／`matSortDirection`／`matSortStart`／`matSortDisableClear`，輸出 `matSortChange` | ✅ | `node_modules/@angular/material/types/_sort-chunk.d.ts:82` | — |
| `@angular/material/sort/testing` 的 `MatSortHarness.getSortHeaders({ label })`、`getActiveHeader()`；`MatSortHeaderHarness.click()`、`getLabel()`、`getSortDirection()` | ✅ | `package.json` exports `./sort/testing`；`types/sort-testing.d.ts:12-44` | — |
| `linkedSignal({ source, computation })` | ✅ | `budgets.page.ts:70` 已經這樣用 | — |
| jsdom 的 `localStorage` 可以讀寫 | ✅ | 用臨時的 probe spec 實測通過（已刪除） | — |
| jsdom 的 `Element.prototype.scrollIntoView` | ❌ 不存在 | probe spec 斷言 `typeof === 'undefined'` 通過 | 測試自己補 stub（T4） |
| 表單 `saved = output<TransactionDto>()` | ✅ | `transaction-form.ts:106` | — |
| `EditTransactionDialogResult = 'saved' \| 'stale'` | ✅ | `edit-transaction-dialog.ts:10`；spec `closes_as_saved` 斷言 `'saved'` | T5 改型別並更新這條測試 |
| 清單依 `budgetMonth` 篩選；`TransactionDto.budgetMonth: number` | ✅ | `ListTransactions.cs:46-50`、`dto.ts:56` | 提示用 `dto.budgetMonth` 和目前月份比較 |
| `formatBudgetMonth(202602)` 回傳 `'2026/02'` | ✅ | `shared/dates.ts:19` | — |
| `Notifier.show(message)` | ✅ | `core/errors/notifier.ts` | — |
| 既有清單測試 `keeps_backend_order` 斷言 `['03/20', '03/01']` | ⚠️ 會和預設的日期升冪衝突 | `transaction-list.spec.ts:149-152` | T3 改寫成 `sorts_by_date_ascending_by_default`，這是**刻意的行為改變** |
| 其他清單測試的多筆資料 id 依 a、b、c 排，日期相同或已經遞增 | ✅ | 逐一檢查 `transaction-list.spec.ts` | 預設排序不會改變它們的順序 |
| 頁面 spec 的 `reloads_when_closed_as_%s` 用 `'saved'` 字串 | ✅ | `transactions.page.spec.ts:338` | T6 改成以 dto 關閉 |
| 對話框檔頭的註解寫「清單不必捲動，關閉後停在原本的位置」 | ✅ | `edit-transaction-dialog.ts:12` | T5 改寫註解：位置仍然不變，除非那一列不在畫面內 |
| 新增的兩個 `transaction-sort*.ts` 尚未存在 | ✅ | `ls features/transactions` | — |
| 計畫自查：頁面 spec 中，會觸發捲動的測試不只有「highlight after save」區塊 | ⚠️ 初稿把 stub 放在子 describe | 編輯對話框區塊的 `reloads_when_closed_as_saved` 也會以 dto 關閉並觸發捲動 | stub 移到頁面 spec 的最外層（T6 Step 1-2b） |
| `MatSelectHarness.clickOptions`／`getValueText`、`vi.fn().mock.contexts` | ✅ | 頁面 spec 已在用 `MatSelectHarness`；Vitest 5 的 mock API 有 `contexts` | — |
| 清單元件目前沒有 import `inject` | ✅ | `transaction-list.ts:1` | T3 併入既有的 `@angular/core` import |

---

## Task 1：排序純函式
**Files:** Create：`features/transactions/transaction-sort.ts`、`transaction-sort.spec.ts`

規則集中在一個地方，清單和窄螢幕選單共用。容易出錯的是「方向反轉要套用到整個比較式」：同一天的次序、金額相同時的次序都要跟著反轉，所以降冪時，最後建立的那一筆才會排最前面（spec 3.1）。型別名稱加上 `Transaction` 前綴，避免和 `@angular/material/sort` 的 `SortDirection` 撞名。

- [ ] Step 1：寫失敗測試 `transaction-sort.spec.ts`
```ts
import { describe, expect, it } from 'vitest';
import { DEFAULT_SORT, parseSort, serializeSort, sortTransactions } from './transaction-sort';

const t = (id: string, date: string, amount: number) => ({ id, date, amount });
const ids = (list: { id: string }[]) => list.map(item => item.id);

describe('sortTransactions', () => {
  // id 模擬 Guid v7：字串順序即建立順序
  const list = [
    t('0190-b', '2026-03-15', -100),
    t('0190-a', '2026-03-15', 300),
    t('0190-c', '2026-03-01', -50),
    t('0190-d', '2026-03-20', -300),
  ];

  it('日期升冪時同一天依建立順序', () => {
    expect(ids(sortTransactions(list, { key: 'date', direction: 'asc' }))).toEqual(['0190-c', '0190-a', '0190-b', '0190-d']);
  });

  it('日期降冪時同一天最後建立的在前', () => {
    expect(ids(sortTransactions(list, { key: 'date', direction: 'desc' }))).toEqual(['0190-d', '0190-b', '0190-a', '0190-c']);
  });

  it('金額依絕對值排序，相同時依日期再依建立順序，整體跟著方向反轉', () => {
    expect(ids(sortTransactions(list, { key: 'amount', direction: 'asc' }))).toEqual(['0190-c', '0190-b', '0190-a', '0190-d']);
    expect(ids(sortTransactions(list, { key: 'amount', direction: 'desc' }))).toEqual(['0190-d', '0190-a', '0190-b', '0190-c']);
  });

  it('不改動傳入的陣列', () => {
    const before = ids(list);
    sortTransactions(list, { key: 'date', direction: 'desc' });
    expect(ids(list)).toEqual(before);
  });
});

describe('parseSort / serializeSort', () => {
  it('可以來回轉換', () => {
    expect(serializeSort({ key: 'amount', direction: 'desc' })).toBe('amount-desc');
    expect(parseSort('amount-desc')).toEqual({ key: 'amount', direction: 'desc' });
  });

  it.each([null, '', 'date', 'note-asc', 'date-up'])('無法解析的 %s 退回預設', value => {
    expect(parseSort(value)).toEqual(DEFAULT_SORT);
  });
});
```
- [ ] Step 2：執行 `npx ng test --watch=false --include src/app/features/transactions/transaction-sort.spec.ts`。預期因為找不到 `./transaction-sort` 模組而失敗，不是因為打錯字。
- [ ] Step 3：最小實作 `transaction-sort.ts`
```ts
import { TransactionDto } from '../../core/api/dto';

export type TransactionSortKey = 'date' | 'amount';
export type TransactionSortDirection = 'asc' | 'desc';
export interface TransactionSort { key: TransactionSortKey; direction: TransactionSortDirection }

// 和後端預設的 OrderBy(Date).ThenBy(Id) 一致
export const DEFAULT_SORT: TransactionSort = { key: 'date', direction: 'asc' };

type Sortable = Pick<TransactionDto, 'id' | 'date' | 'amount'>;

const compareText = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);
// date 是 yyyy-MM-dd、id 是 Guid v7 的小寫 hex，兩者的字串順序都等於時間順序（spec 2）
const byDate = (a: Sortable, b: Sortable) => compareText(a.date, b.date) || compareText(a.id, b.id);
const byAmount = (a: Sortable, b: Sortable) => Math.abs(a.amount) - Math.abs(b.amount) || byDate(a, b);

// 方向套用到整個比較式：同一天、同金額的次序也跟著反轉（spec 3.1）
export function sortTransactions<T extends Sortable>(transactions: readonly T[], sort: TransactionSort): T[] {
  const compare = sort.key === 'date' ? byDate : byAmount;
  const sign = sort.direction === 'asc' ? 1 : -1;
  return [...transactions].sort((a, b) => sign * compare(a, b));
}

export function serializeSort(sort: TransactionSort): string {
  return `${sort.key}-${sort.direction}`;
}

export function parseSort(value: string | null): TransactionSort {
  const match = /^(date|amount)-(asc|desc)$/.exec(value ?? '');
  return match === null
    ? DEFAULT_SORT
    : { key: match[1] as TransactionSortKey, direction: match[2] as TransactionSortDirection };
}
```
- [ ] Step 4：單一檔案測試。預期：**10 passed**，0 failed。
- [ ] Step 5：全部測試。預期：**Test Files 51、Tests 480 passed**。
- [ ] Step 6：Commit
```powershell
git add web/src/app/features/transactions/transaction-sort.ts web/src/app/features/transactions/transaction-sort.spec.ts
git commit -m "feat(web): 新增交易排序規則（日期／金額絕對值，方向套用到同日與同額次序）"
```

## Task 2：排序偏好 service
**Files:** Create：`features/transactions/transaction-sort-preference.ts`、`transaction-sort-preference.spec.ts`

閱讀偏好要跨帳本、跨次造訪保存，但不需要伺服器（spec 3.2）。只有這個 service 碰 `localStorage`，元件不直接接觸。停用儲存空間時 `localStorage` 會丟例外，這裡吞掉，讓排序退化成「這次有效、不記住」。這是唯一一處刻意的 try/catch，原因寫在註解裡。

- [ ] Step 1：寫失敗測試 `transaction-sort-preference.spec.ts`
```ts
import { TestBed } from '@angular/core/testing';
import { DEFAULT_SORT } from './transaction-sort';
import { SORT_STORAGE_KEY, TransactionSortPreference } from './transaction-sort-preference';

describe('TransactionSortPreference', () => {
  beforeEach(() => localStorage.clear());
  afterEach(() => vi.restoreAllMocks());

  const create = () => TestBed.inject(TransactionSortPreference);

  it('defaults_to_date_ascending', () => {
    expect(create().sort()).toEqual(DEFAULT_SORT);
  });

  it('set_updates_signal_and_storage', () => {
    const preference = create();
    preference.set({ key: 'amount', direction: 'desc' });
    expect(preference.sort()).toEqual({ key: 'amount', direction: 'desc' });
    expect(localStorage.getItem(SORT_STORAGE_KEY)).toBe('amount-desc');
  });

  it('reads_stored_value', () => {
    localStorage.setItem(SORT_STORAGE_KEY, 'date-desc');
    expect(create().sort()).toEqual({ key: 'date', direction: 'desc' });
  });

  it('falls_back_when_stored_value_is_corrupt', () => {
    localStorage.setItem(SORT_STORAGE_KEY, 'garbage');
    expect(create().sort()).toEqual(DEFAULT_SORT);
  });

  it('still_sorts_for_this_visit_when_storage_throws', () => {
    const denied = () => { throw new DOMException('denied', 'SecurityError'); };
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(denied);
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(denied);
    const preference = create();
    expect(preference.sort()).toEqual(DEFAULT_SORT);
    preference.set({ key: 'date', direction: 'desc' });
    expect(preference.sort()).toEqual({ key: 'date', direction: 'desc' });
  });
});
```
- [ ] Step 2：執行單一檔案測試。預期因為找不到 `./transaction-sort-preference` 模組而失敗。
- [ ] Step 3：最小實作 `transaction-sort-preference.ts`
```ts
import { Injectable, signal } from '@angular/core';
import { TransactionSort, parseSort, serializeSort } from './transaction-sort';

export const SORT_STORAGE_KEY = 'sixjars.transactions.sort';

// 閱讀偏好：每台瀏覽器各自記住，所有帳本共用（spec 3.2）
@Injectable({ providedIn: 'root' })
export class TransactionSortPreference {
  private readonly current = signal<TransactionSort>(parseSort(readStorage()));
  readonly sort = this.current.asReadonly();

  set(sort: TransactionSort): void {
    this.current.set(sort);
    writeStorage(serializeSort(sort));
  }
}

// 停用儲存空間（隱私模式、封鎖 cookie）時 localStorage 會丟 SecurityError。
// 這是瀏覽器環境的預期狀況，不是程式錯誤：退化成「這次有效、不記住」，不交給全域例外處理（spec 3.2）
function readStorage(): string | null {
  try {
    return localStorage.getItem(SORT_STORAGE_KEY);
  } catch {
    return null;
  }
}

function writeStorage(value: string): void {
  try {
    localStorage.setItem(SORT_STORAGE_KEY, value);
  } catch {
    // 同上
  }
}
```
- [ ] Step 4：單一檔案測試。預期：**5 passed**。
- [ ] Step 5：全部測試。預期：**Test Files 52、Tests 485 passed**。
- [ ] Step 6：Commit
```powershell
git add web/src/app/features/transactions/transaction-sort-preference.ts web/src/app/features/transactions/transaction-sort-preference.spec.ts
git commit -m "feat(web): 以 localStorage 保存交易排序偏好，儲存空間停用時退化為不記住"
```

> **Checkpoint A**：測試全綠、2 個 commit，可以在這裡收工。

## Task 3：清單排序（表頭＋窄螢幕選單）
**Files:** Modify：`transaction-list.ts`、`transaction-list.html`、`transaction-list.scss`、`transaction-list.spec.ts`

- **最容易錯的地方**：`MatSort` 只當 UI，資料由 `rows` computed 依偏好排序。如果誤把資料交給 `MatTableDataSource.sort`，就會出現兩套排序邏輯。
- `matSortStart="desc"` 加上 `matSortDisableClear`，循環就只剩 `desc ↔ asc`。目前作用中的是日期升冪時，點日期會變成降冪。
- 金額欄靠右對齊，所以箭頭放在文字前面（`arrowPosition="before"`），容器也要靠右。
- 既有的 `keeps_backend_order` 會被這次的預設排序推翻，要改寫（見事實查核）。

- [ ] Step 1：寫失敗測試。在 `transaction-list.spec.ts` 做以下修改：
  1. import 加上 `import { MatSortHarness } from '@angular/material/sort/testing';`、`import { MatSelectHarness } from '@angular/material/select/testing';`、`import { SORT_STORAGE_KEY } from './transaction-sort-preference';`
  2. 在 `describe('TransactionList', ...)` 的最上面加 `beforeEach(() => localStorage.clear());`
  3. 把 `keeps_backend_order` 換成：
```ts
  it('sorts_by_date_ascending_by_default', async () => {
    const { cellTexts } = await setup([tx({ id: 'a', date: '2026-03-20' }), tx({ id: 'b', date: '2026-03-01' })]);
    expect((await cellTexts()).map(row => row[0])).toEqual(['03/01', '03/20']);
  });
```
  4. 在 describe 的最後加上：
```ts
  describe('sorting', () => {
    // 金額欄的文字可以分辨每一列：a=-300、b=-100（同一天，a 先建立）、c=50（較早的日期）
    const list = () => [
      tx({ id: 'b', date: '2026-03-15', amount: -100 }),
      tx({ id: 'a', date: '2026-03-15', amount: -300 }),
      tx({ id: 'c', date: '2026-03-01', amount: 50, kind: 'Income' }),
    ];
    const amounts = async (cellTexts: () => Promise<string[][]>) => (await cellTexts()).map(row => row[4]);
    const header = async (loader: Awaited<ReturnType<typeof setup>>['loader'], label: string) =>
      (await (await loader.getHarness(MatSortHarness)).getSortHeaders({ label }))[0];

    it('date_header_sorts_descending_first_then_toggles_and_saves', async () => {
      const { loader, cellTexts } = await setup(list());
      await (await header(loader, '日期')).click();
      expect(await amounts(cellTexts)).toEqual(['-100', '-300', '50']);
      expect(localStorage.getItem(SORT_STORAGE_KEY)).toBe('date-desc');
      await (await header(loader, '日期')).click();
      expect(await amounts(cellTexts)).toEqual(['50', '-300', '-100']);
      expect(localStorage.getItem(SORT_STORAGE_KEY)).toBe('date-asc');
    });

    it('amount_header_sorts_largest_absolute_first', async () => {
      const { loader, cellTexts } = await setup(list());
      await (await header(loader, '金額')).click();
      expect(await amounts(cellTexts)).toEqual(['-300', '-100', '50']);
      expect(localStorage.getItem(SORT_STORAGE_KEY)).toBe('amount-desc');
    });

    it('narrow_screen_select_changes_sort', async () => {
      const { loader, cellTexts } = await setup(list());
      const select = await loader.getHarness(MatSelectHarness.with({ selector: '.sort-select' }));
      await select.clickOptions({ text: '金額 小→大' });
      expect(await amounts(cellTexts)).toEqual(['50', '-100', '-300']);
      expect(localStorage.getItem(SORT_STORAGE_KEY)).toBe('amount-asc');
    });

    it('restores_saved_sort_in_header_and_select', async () => {
      localStorage.setItem(SORT_STORAGE_KEY, 'amount-desc');
      const { loader, cellTexts } = await setup(list());
      expect(await amounts(cellTexts)).toEqual(['-300', '-100', '50']);
      const active = (await (await loader.getHarness(MatSortHarness)).getActiveHeader())!;
      expect(await active.getLabel()).toBe('金額');
      expect(await active.getSortDirection()).toBe('desc');
      const select = await loader.getHarness(MatSelectHarness.with({ selector: '.sort-select' }));
      expect(await select.getValueText()).toBe('金額 大→小');
    });
  });
```
- [ ] Step 2：執行單一檔案測試。預期 `sorts_by_date_ascending_by_default` 和 `sorting` 底下的 4 條失敗：前者的順序不對，後者找不到 `MatSortHarness` 或 `.sort-select`。其餘既有測試要維持通過。
- [ ] Step 3：最小實作。
  - `transaction-list.ts`：
```ts
// import 增加
import { inject } from '@angular/core';  // 併入既有的 @angular/core import
import { MatSelectModule } from '@angular/material/select';
import { MatSortModule, Sort } from '@angular/material/sort';
import { TransactionSort, parseSort, serializeSort, sortTransactions } from './transaction-sort';
import { TransactionSortPreference } from './transaction-sort-preference';

// 窄螢幕看不到表頭，用選單提供同樣的四種排序（spec 3.3）
const SORT_OPTIONS = [
  { value: 'date-desc', label: '日期 新→舊' },
  { value: 'date-asc', label: '日期 舊→新' },
  { value: 'amount-desc', label: '金額 大→小' },
  { value: 'amount-asc', label: '金額 小→大' },
] as const;

// @Component imports 加上 MatSelectModule、MatSortModule

// class 內
  private readonly preference = inject(TransactionSortPreference);
  protected readonly sort = this.preference.sort;
  protected readonly sortValue = computed(() => serializeSort(this.sort()));
  protected readonly sortOptions = SORT_OPTIONS;

// rows computed：把 this.transactions().map(...) 改成
    return sortTransactions(this.transactions(), this.sort()).map(dto => { ... });

  // MatSort 只當 UI；資料由 rows 依偏好排序（spec 3.3）。matSortDisableClear 下不會有空方向
  protected onSortChange(sort: Sort): void {
    if (sort.direction !== '') {
      this.applySort({ key: sort.active as TransactionSort['key'], direction: sort.direction });
    }
  }

  protected onSortSelect(value: string): void {
    this.applySort(parseSort(value));
  }

  private applySort(sort: TransactionSort): void {
    this.preference.set(sort);
  }
```
  - `transaction-list.html`：在 `} @else {` 之後、`<table>` 之前加上選單，並修改 table、日期與金額的表頭：
```html
  <mat-form-field class="sort-field" subscriptSizing="dynamic">
    <mat-select class="sort-select" aria-label="排序" [value]="sortValue()" (valueChange)="onSortSelect($event)">
      @for (option of sortOptions; track option.value) {
        <mat-option [value]="option.value">{{ option.label }}</mat-option>
      }
    </mat-select>
  </mat-form-field>
  <table mat-table [dataSource]="rows()"
         matSort [matSortActive]="sort().key" [matSortDirection]="sort().direction"
         matSortDisableClear matSortStart="desc" (matSortChange)="onSortChange($event)">
    <!-- date -->
      <th mat-header-cell *matHeaderCellDef mat-sort-header>日期</th>
    <!-- amount -->
      <th mat-header-cell *matHeaderCellDef mat-sort-header arrowPosition="before" class="amount">金額</th>
```
  - `transaction-list.scss`：
```scss
// 金額欄靠右，排序箭頭與文字一起靠右
th.amount .mat-sort-header-container { justify-content: flex-end; }

// 寬螢幕用表頭排序，窄螢幕才顯示選單（spec 3.3）
.sort-field { display: none; }
```
    在既有的 `@media (max-width: 719px)` 區塊內加上：
```scss
  .sort-field {
    display: block;
    width: 11em;
    margin: 8px 0 4px auto;
  }
```
- [ ] Step 4：單一檔案測試。預期：既有測試全部通過，加上新增的 4 條。
- [ ] Step 5：全部測試。預期：**Test Files 52、Tests 489 passed**（新增 4 條，改寫 1 條）。
- [ ] Step 6：Commit
```powershell
git add web/src/app/features/transactions/transaction-list.ts web/src/app/features/transactions/transaction-list.html web/src/app/features/transactions/transaction-list.scss web/src/app/features/transactions/transaction-list.spec.ts
git commit -m "feat(web): 交易清單可依日期、金額排序，窄螢幕改用排序選單，偏好跨帳本保存"
```

## Task 4：清單高亮與捲動
**Files:** Modify：`transaction-list.ts`、`transaction-list.html`、`transaction-list.scss`、`transaction-list.spec.ts`

- 每次清單資料或排序改變，row 物件都會重建，`mat-table` 沒有 trackBy，所以 DOM 會重建、CSS 動畫會重播。
- 因此使用者改排序時要清掉高亮：`flashId` 用 `linkedSignal`，以 `highlight` input 本身當 source。頁面每次給一個新物件（即使是同一筆）都會重新套用，改排序時則設成 null。
- 捲動要等列渲染完成，所以用 `afterNextRender`。

- [ ] Step 1：寫失敗測試。在 `transaction-list.spec.ts` 做以下修改：
  1. import 加上 `import { TransactionHighlight } from './transaction-list';`（和 `TransactionList` 併成同一行）
  2. `setup` 多一個參數 `highlight: TransactionHighlight | null = null`，在設定 `book` 之後加 `fixture.componentRef.setInput('highlight', highlight);`，回傳的物件加上 `fixture`。
  3. 加上：
```ts
  describe('highlight', () => {
    // jsdom 沒有 scrollIntoView
    let scrollIntoView: ReturnType<typeof vi.fn<Element['scrollIntoView']>>;
    beforeEach(() => {
      scrollIntoView = vi.fn<Element['scrollIntoView']>();
      Element.prototype.scrollIntoView = scrollIntoView;
    });
    afterEach(() => {
      delete (Element.prototype as { scrollIntoView?: unknown }).scrollIntoView;
    });

    const two = () => [tx({ id: 'a', amount: -300 }), tx({ id: 'b', amount: -100 })];
    const highlighted = (element: HTMLElement) =>
      [...element.querySelectorAll('tr.mat-mdc-row')].map(row => row.classList.contains('highlighted'));

    it('marks_highlighted_row_without_scrolling', async () => {
      const { element } = await setup(two(), BOOK, false, { id: 'b', scroll: false });
      expect(highlighted(element)).toEqual([false, true]);
      expect(scrollIntoView).not.toHaveBeenCalled();
    });

    it('scrolls_highlighted_row_into_view_when_requested', async () => {
      const { element } = await setup(two(), BOOK, false, { id: 'b', scroll: true });
      expect(scrollIntoView).toHaveBeenCalledExactlyOnceWith({ block: 'nearest', behavior: 'smooth' });
      expect(scrollIntoView.mock.contexts[0]).toBe(element.querySelector('tr.highlighted'));
    });

    it('clears_highlight_when_sort_changes', async () => {
      const { element, loader } = await setup(two(), BOOK, false, { id: 'b', scroll: false });
      const [dateHeader] = await (await loader.getHarness(MatSortHarness)).getSortHeaders({ label: '日期' });
      await dateHeader.click();
      expect(element.querySelector('tr.highlighted')).toBeNull();
    });

    it('reapplies_when_given_a_new_highlight_for_the_same_row', async () => {
      const { element, loader, fixture } = await setup(two(), BOOK, false, { id: 'b', scroll: false });
      const [dateHeader] = await (await loader.getHarness(MatSortHarness)).getSortHeaders({ label: '日期' });
      await dateHeader.click();
      fixture.componentRef.setInput('highlight', { id: 'b', scroll: false });
      await fixture.whenStable();
      expect(element.querySelector('tr.highlighted')).not.toBeNull();
    });
  });
```
- [ ] Step 2：執行單一檔案測試。預期 TypeScript 編譯失敗：`TransactionHighlight` 沒有匯出、`highlight` 不是 input。這是預期中的失敗原因。
- [ ] Step 3：最小實作。
  - `transaction-list.ts`：
```ts
// @angular/core import 增加 ElementRef、Injector、afterNextRender、effect、linkedSignal

// 存檔後要標示的那一筆；scroll 只在編輯後為 true，新增時不捲動以免和連續記帳的焦點打架（spec 3.5）
export interface TransactionHighlight { id: string; scroll: boolean }

// class 內
  readonly highlight = input<TransactionHighlight | null>(null);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);

  // 以 highlight 物件本身為 source：新物件（即使是同一筆）就重新套用；
  // 改排序時清掉，因為列會重建、動畫會重播（spec 3.3）
  protected readonly flashId = linkedSignal<TransactionHighlight | null, string | null>({
    source: this.highlight,
    computation: highlight => highlight?.id ?? null,
  });

  constructor() {
    effect(() => {
      if (this.highlight()?.scroll) {
        // 等列渲染完成；已經在畫面內就不捲動（block: nearest）
        afterNextRender(() => {
          this.host.nativeElement.querySelector('tr.highlighted')?.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
        }, { injector: this.injector });
      }
    });
  }

// applySort 增加
    this.flashId.set(null);
```
  - `transaction-list.html`：在 `<tr mat-row ...>` 加上 `[class.highlighted]="row.dto.id === flashId()"`。
  - `transaction-list.scss`：
```scss
// 存檔後的標示：背景色淡出，跑完就恢復原樣，不需要計時器（spec 3.3）
tr.mat-mdc-row.highlighted { animation: row-highlight 2.5s ease-out; }

@keyframes row-highlight {
  from { background-color: var(--mat-sys-tertiary-container); }
  to { background-color: transparent; }
}
```
- [ ] Step 4：單一檔案測試。預期新增的 4 條和既有測試全部通過。
- [ ] Step 5：全部測試。預期：**Test Files 52、Tests 493 passed**。
- [ ] Step 6：Commit
```powershell
git add web/src/app/features/transactions/transaction-list.ts web/src/app/features/transactions/transaction-list.html web/src/app/features/transactions/transaction-list.scss web/src/app/features/transactions/transaction-list.spec.ts
git commit -m "feat(web): 交易清單可高亮指定的交易並選擇性捲入畫面，改排序時清除"
```

> **Checkpoint B**：清單本身的功能完成，測試全綠。

## Task 5：編輯對話框以 dto 關閉
**Files:** Modify：`edit-transaction-dialog.ts`、`edit-transaction-dialog.spec.ts`

頁面要知道剛存的是哪一筆、存到哪個月份，才能決定高亮或提示（spec 3.4）。表單的 `saved` 本來就會帶出 dto，這裡只是把它傳出去。

- [ ] Step 1：修改測試 `closes_as_saved`：
```ts
  it('closes_with_saved_transaction', async () => {
    const { close, form } = await open();
    form.saved.emit(TX);
    expect(close).toHaveBeenCalledExactlyOnceWith(TX);
  });
```
- [ ] Step 2：執行 `npx ng test --watch=false --include src/app/features/transactions/edit-transaction-dialog.spec.ts`。預期這條失敗，訊息是 called with `'saved'`。
- [ ] Step 3：實作：
```ts
// saved：已更新，帶回存好的交易，頁面用來高亮；stale：版本過期或已被刪除（表單已通知）。
// 兩者都要重新載入清單；取消時為 undefined
export type EditTransactionDialogResult = TransactionDto | 'stale';

// 在對話框編輯，關閉後清單停在原本的位置；只有那一列不在畫面內時（例如改了日期）才捲過去（spec 3.5）
```
  template 裡的 `(saved)="dialogRef.close('saved')"` 改成 `(saved)="dialogRef.close($event)"`。
- [ ] Step 4：單一檔案測試全部通過。
- [ ] Step 5：全部測試。預期：**Tests 493 passed**（數量不變）。頁面 spec 的 `reloads_when_closed_as_saved` 用的是 `unknown` 型別的 `'saved'` 字串，到 T6 之前仍然會通過。
- [ ] Step 6：Commit
```powershell
git add web/src/app/features/transactions/edit-transaction-dialog.ts web/src/app/features/transactions/edit-transaction-dialog.spec.ts
git commit -m "feat(web): 編輯對話框存檔時帶回交易，供清單高亮"
```

## Task 6：頁面接線（待高亮與提示）
**Files:** Modify：`transactions.page.ts`、`transactions.page.html`、`transactions.page.spec.ts`

- 待高亮要在**清單請求完成時**處理，而不是存檔當下：存檔時新清單還沒回來，太早設定的話，找不到那一列，也沒辦法判斷要不要提示。
- 處理一次就清掉。沒有待高亮時的載入（換月份、改篩選、刪除）一律清掉 `highlight`，避免舊的高亮在新資料重建的列上重播。
- 請求失敗時，`catchError` 會回傳 `EMPTY`，待高亮就留到下次載入再處理。這可以接受：下次載入時，那一筆在清單裡就高亮，不在就提示。

- [ ] Step 1：寫失敗測試。在 `transactions.page.spec.ts` 做以下修改：
  1. import 加上 `import { TransactionList } from './transaction-list';`
  2. `setup` 回傳的物件加上 `list: () => fixture.debugElement.query(By.directive(TransactionList)).componentInstance as TransactionList,`
  2b. 最外層 `describe('TransactionsPage')` 加上 jsdom 缺少的 `scrollIntoView` stub。這一定要放在**最外層**：編輯對話框的測試（`reloads_when_closed_as_saved`、`highlights_and_scrolls_after_edit`）也會觸發捲動，`afterNextRender` 裡對 `undefined` 呼叫會丟出 TypeError。
```ts
  beforeEach(() => {
    Element.prototype.scrollIntoView = vi.fn<Element['scrollIntoView']>();
  });
  // 併入既有的 afterEach
  afterEach(() => {
    delete (Element.prototype as { scrollIntoView?: unknown }).scrollIntoView;
  });
```
  3. 把 `it.each(['saved', 'stale'])('reloads_when_closed_as_%s', ...)` 換成：
```ts
    it.each([
      { name: 'saved', result: TX as unknown },
      { name: 'stale', result: 'stale' as unknown },
    ])('reloads_when_closed_as_$name', async ({ result }) => {
      const page = await setup('/books/book-1/transactions?month=202603', () => result);
      await page.flushList(202603, [TX]);
      await page.clickRow();
      await page.flushList(202603, [TX]);
    });

    it('highlights_and_scrolls_after_edit', async () => {
      const page = await setup('/books/book-1/transactions?month=202603', () => TX);
      await page.flushList(202603, [TX]);
      await page.clickRow();
      await page.flushList(202603, [TX]);
      expect(page.list().highlight()).toEqual({ id: 'tx-1', scroll: true });
    });

    it('does_not_highlight_when_stale', async () => {
      const page = await setup('/books/book-1/transactions?month=202603', () => 'stale');
      await page.flushList(202603, [TX]);
      await page.clickRow();
      await page.flushList(202603, [TX]);
      expect(page.list().highlight()).toBeNull();
    });
```
  4. 在 `reloads_after_create` 之後加上：
```ts
  describe('highlight after save', () => {
    it('highlights_created_transaction_without_scrolling', async () => {
      const page = await setup('/books/book-1/transactions?month=202603');
      await page.flushList(202603, []);
      page.form().saved.emit(TX);
      await page.stable();
      await page.flushList(202603, [TX]);
      expect(page.list().highlight()).toEqual({ id: 'tx-1', scroll: false });
      expect(page.notifier.show).not.toHaveBeenCalled();
    });

    it('notifies_when_saved_to_another_month', async () => {
      const page = await setup('/books/book-1/transactions?month=202603');
      await page.flushList(202603, []);
      page.form().saved.emit({ ...TX, date: '2026-02-28', budgetMonth: 202602 });
      await page.stable();
      await page.flushList(202603, []);
      expect(page.notifier.show).toHaveBeenCalledExactlyOnceWith('已記錄到 2026/02，目前清單看不到');
      expect(page.list().highlight()).toBeNull();
    });

    it('notifies_when_saved_but_filtered_out', async () => {
      const page = await setup('/books/book-1/transactions?month=202603&tag=tag-trip');
      const url = `${listUrl(202603)}&tagId=tag-trip`;
      page.httpTesting.expectOne(url).flush([]);
      await page.stable();
      page.form().saved.emit(TX);
      await page.stable();
      page.httpTesting.expectOne(url).flush([]);
      await page.stable();
      expect(page.notifier.show).toHaveBeenCalledExactlyOnceWith('已儲存，但不符合目前的篩選條件');
    });

    it('clears_highlight_on_next_load', async () => {
      const page = await setup('/books/book-1/transactions?month=202603');
      await page.flushList(202603, []);
      page.form().saved.emit(TX);
      await page.stable();
      await page.flushList(202603, [TX]);
      await TestBed.inject(Router).navigateByUrl('/books/book-1/transactions?month=202604');
      await page.stable();
      await page.flushList(202604, [TX]);
      expect(page.list().highlight()).toBeNull();
    });
  });
```
- [ ] Step 2：執行 `npx ng test --watch=false --include src/app/features/transactions/transactions.page.spec.ts`。預期新增的高亮與提示測試失敗（`highlight()` 是 null、`notifier` 沒有被呼叫），失敗原因不是編譯錯誤。`reloads_when_closed_as_*` 應該照樣通過。
- [ ] Step 3：最小實作。
  - `transactions.page.ts`：
```ts
// import 調整
import { EMPTY, catchError, filter, map, switchMap, tap } from 'rxjs';
import { budgetMonthOf, formatBudgetMonth, parseBudgetMonth } from '../../shared/dates';
import { EditTransactionDialogResult, editTransaction } from './edit-transaction-dialog';
import { TransactionHighlight, TransactionList } from './transaction-list';

const SAVED_BUT_FILTERED_MESSAGE = '已儲存，但不符合目前的篩選條件';

// class 內
  // 存檔後等清單重新載入完成，再決定高亮或提示（spec 3.5）
  private pendingHighlight: { dto: TransactionDto; scroll: boolean } | null = null;
  protected readonly highlight = signal<TransactionHighlight | null>(null);

// transactions 的 switchMap 改成
      switchMap(({ bookId, month, filter }) => this.transactionApi.list(bookId, month, filter).pipe(
        tap(list => this.resolveHighlight(list, month)),
        catchError(() => EMPTY),
      )),

  // 新增只高亮、不捲動：表單把焦點放回金額欄，捲走會和連續記帳打架（Q13）
  protected onSaved(dto: TransactionDto): void {
    this.reloadWithHighlight(dto, false);
  }

// edit() 的訂閱改成
      .pipe(filter((result): result is EditTransactionDialogResult => result !== undefined), takeUntilDestroyed(this.destroyRef))
      .subscribe(result => result === 'stale' ? this.reloadList() : this.reloadWithHighlight(result, true));

  private reloadWithHighlight(dto: TransactionDto, scroll: boolean): void {
    this.pendingHighlight = { dto, scroll };
    this.reloadList();
  }

  // 只處理一次；沒有待高亮的載入（換月份、篩選、刪除）一律清掉，免得重建的列重播動畫
  private resolveHighlight(list: TransactionDto[], month: number): void {
    const pending = this.pendingHighlight;
    this.pendingHighlight = null;
    if (pending !== null && list.some(transaction => transaction.id === pending.dto.id)) {
      this.highlight.set({ id: pending.dto.id, scroll: pending.scroll });
      return;
    }
    this.highlight.set(null);
    if (pending !== null) {
      this.notifier.show(pending.dto.budgetMonth === month
        ? SAVED_BUT_FILTERED_MESSAGE
        : `已記錄到 ${formatBudgetMonth(pending.dto.budgetMonth)}，目前清單看不到`);
    }
  }
```
  - `transactions.page.html`：`<app-transaction-form [book]="book" (saved)="onSaved($event)" />`；`<app-transaction-list>` 加上 `[highlight]="highlight()"`。
- [ ] Step 4：單一檔案測試全部通過。
- [ ] Step 5：全部測試。預期：**Test Files 52、Tests 499 passed**（新增 6 條：編輯後高亮、stale 不高亮、新增後高亮、別的月份、被篩選、清除；改寫 1 條）。
- [ ] Step 6：Commit
```powershell
git add web/src/app/features/transactions/transactions.page.ts web/src/app/features/transactions/transactions.page.html web/src/app/features/transactions/transactions.page.spec.ts
git commit -m "feat(web): 存檔後高亮剛存的交易，不在目前清單時提示月份或篩選"
```

> **Checkpoint C**：功能完成。

## 執行紀錄（2026-12-04 回寫）

依「committed code 才是權威」，以下記錄執行時和上面 snippet 不同的地方：

- **`vi.fn()` 必須帶型別參數**（T4、T6）：Vitest 5 中，未帶型別的 `vi.fn()` 推斷為 `Mock<Procedure | Constructable>`，無法指定給 `Element.prototype.scrollIntoView`（TS2322）。已改成 `vi.fn<Element['scrollIntoView']>()`，上面的 snippet 也已同步更新。T4 Step 2 實際看到兩個編譯錯誤：預期中的「`TransactionHighlight` 未匯出」，以及這個型別錯誤。修掉型別錯誤後，才只剩預期中的失敗原因。
- **T6 有兩條測試在 Step 2 就會通過**：`does_not_highlight_when_stale`、`clears_highlight_on_next_load`。原因是 `highlight` 的初始值本來就是 null。它們是防止退化的保護，不是驅動實作的測試。已經用變異測試確認 `clears_highlight_on_next_load` 有效：拿掉 `resolveHighlight` 中的 `this.highlight.set(null)` 後它會失敗。
- **變異測試**：
  - T4 拿掉 `applySort` 中的 `this.flashId.set(null)`，`clears_highlight_when_sort_changes` 失敗。
  - T6 的變異見上一點。
  - 兩次變異都已還原，最後才 commit。
- **每個 Task 實際的全部測試數字**和預測完全一致：480 → 485 → 489 → 493 → 493 → 499。
- **手動驗證尚未執行**：需要本機 https 加上 Google 登入，自動化工具無法代為登入。

## 完成後的驗證
- [x] `npx ng test --watch=false`：**Test Files 52 passed、Tests 499 passed**（基準線 50／470；測試數量是預測值，以實際執行結果為準，但不得低於基準線）。
- [x] `npx ng build`：成功，沒有新的 warning。
- [ ] `git status --short`：乾淨。
- [ ] `git log master..HEAD --oneline`：spec／計畫的 docs commit，加上 T1–T6 共 6 個 feat commit。

## 手動驗證（真實瀏覽器，`docs/deploy.md` 的本機 https）
1. 第一次進入交易頁：依日期升冪排列，日期表頭有作用中的箭頭。
2. 點「日期」→ 最新的排在最上面；重新整理頁面、切換到別本帳本，都維持降冪。
3. 點「金額」→ 依絕對值由大到小排列，支出和收入混在一起。
4. 在日期降冪下新增一筆今天的帳 → 它出現在第一列並淡出高亮；畫面不捲動，焦點仍在金額欄，可以直接記下一筆。
5. 補記一筆三天前的帳 → 那一列高亮、畫面不捲動。
6. 新增一筆歸屬月份是下個月的帳 → 出現提示「已記錄到 YYYY/MM，目前清單看不到」。
7. 選一個標籤篩選，新增一筆沒有這個標籤的帳 → 出現提示「已儲存，但不符合目前的篩選條件」。
8. 捲到清單底部，編輯一筆、把日期改到月初 → 對話框關閉後，畫面平滑捲到那一列並高亮。
9. 高亮期間切換排序 → 高亮消失，不會重播。
10. 把視窗縮到 719px 以下（或用手機）：表頭消失，出現排序選單，選單的值和桌機設定一致；改選單後清單跟著重排。
11. DevTools → Application → Local Storage，`sixjars.transactions.sort` 的值和目前的排序一致。

## 後續（不在本計畫內）
- 後端 `sort` 參數（等改成分頁時再做）。
- 提示訊息裡的「前往」按鈕（要先讓 `Notifier` 支援動作按鈕）。
- 其他欄位排序、伺服器端偏好、刪除後的高亮。
