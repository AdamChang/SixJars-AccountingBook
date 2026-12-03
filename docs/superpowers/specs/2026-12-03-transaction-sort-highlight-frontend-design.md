# 交易清單排序與存檔後高亮 前端設計

日期：2026-12-03｜分支：`feat/transaction-sort`｜只動前端，後端不改

## 1. 目標

使用者記完一筆帳，會看下方的交易清單確認有沒有記對。到了月底清單很長，每次都要捲到最下面才看得到。

- **排序**：日期、金額兩欄可以排序，讓最新的（或最大筆的）排在最上面。
- **存檔後高亮**：不管排序和日期，剛存好的那一筆都能一眼找到。

兩者互補：排序解決「捲很久」，高亮解決「確認剛記的那筆」（grilling Q1）。

## 2. 前提（2026-12-03 查證）

- 交易頁一次載入**單一歸屬月份**的全部交易（`budgetMonth` 篩選，`transactions.page.ts:95`），沒有分頁。
- 後端固定 `OrderBy(Date).ThenBy(Id)`（`ListTransactions.cs:81`）。`TransactionId` 是 `Guid.CreateVersion7()`，同一天內的 Id 順序等於建立順序。前端收到的是小寫 hex 字串，前 12 碼是時間戳記，所以字串比較的結果和建立順序一致。
- 表單 `saved` 事件會帶出 API 回傳的 `TransactionDto`（`transaction-form.ts:106`）。新增成功後表單會清空，焦點回到金額欄，方便連續記帳（`transaction-form.ts:246-250`）。
- 編輯對話框關閉時只回傳 `'saved' | 'stale'`（`edit-transaction-dialog.ts:10`），看不出存的是哪一筆。
- 寬度 719px 以下時，清單的表頭列是 `display: none`，改排成兩行的卡片（`transaction-list.scss`），所以看不到表頭上的排序控制。
- 前端目前沒有任何地方使用 `localStorage`。
- `Notifier.show(message)` 只顯示文字，沒有動作按鈕。

## 3. 設計

### 3.1 排序規則（純函式 `transaction-sort.ts`）

- 可排序的欄位只有 `date`、`amount`，方向只有 `asc`、`desc`，不提供「取消排序」（Q8）。
- **日期**：依 `date` 字串比較，同一天再依 `id`（建立順序）；整個比較結果跟著方向反轉。所以降冪時，同一天內最後建立的排最前面（Q3）。
- **金額**：依 `Math.abs(amount)`（Q4），金額相同時依日期、再依 `id`；整個比較結果也跟著方向反轉。
- 預設是 `date asc`，和現在一樣（Q7）。
- 序列化格式為 `"<key>-<direction>"`（例如 `date-desc`）。無法解析時回到預設值。

### 3.2 偏好儲存（`TransactionSortPreference`，root service）

- 存在 `localStorage`，key 是 `sixjars.transactions.sort`。所有帳本共用一個設定（Q6）。
- 對外提供唯讀的 `sort` signal 和 `set(sort)` 方法。
- 停用儲存空間時，`localStorage` 會丟出 `SecurityError`（例如 Safari 的隱私模式或停用 cookie）。這種情況只在這個 service 的兩個存取點吞掉例外，讓排序退化成「這次有效、不記住」。這是瀏覽器環境的預期狀況，不是程式錯誤，所以不交給全域例外處理。

### 3.3 交易清單（`transaction-list`）

- 排序在前端做（Q5）：`rows` computed 先 `sortTransactions(transactions, preference.sort())`，再轉成 row。
- **寬螢幕**：
  - `<table mat-table matSort>` 的屬性：`[matSortActive]`、`[matSortDirection]` 綁定偏好，加上 `matSortDisableClear` 和 `matSortStart="desc"`。第一次點某個欄位時先排降冪。
  - 日期和金額兩欄的表頭加 `mat-sort-header`。
  - 只把 `MatSort` 當 UI 和事件來源；資料不交給 `MatTableDataSource` 排序，而是由 `(matSortChange)` 寫回偏好。
- **窄螢幕**：在表格上方放一個 `mat-select`（`aria-label="排序"`），有四個選項：日期 新→舊、日期 舊→新、金額 大→小、金額 小→大。它和表頭共用同一個偏好。寬度 720px 以上時用 CSS 隱藏這個選單（Q12）。
- **高亮**：
  - 新增 `highlight = input<TransactionHighlight | null>(null)`，型別是 `{ id: string; scroll: boolean }`。
  - 符合的列加上 `highlighted` class，用 CSS animation 讓背景色在 2.5 秒內淡出（Q10）。
  - `scroll` 為 true 時，渲染完成後對那一列呼叫 `scrollIntoView({ block: 'nearest', behavior: 'smooth' })`。
  - 使用者改變排序時清掉高亮。原因是 row 物件每次都會重建，`mat-table` 沒有設定 trackBy，DOM 會跟著重建，動畫就會重播。

### 3.4 編輯對話框

`EditTransactionDialogResult` 從 `'saved' | 'stale'` 改成 `TransactionDto | 'stale'`，存檔時用表單 `saved` 帶出的 dto 關閉對話框。

### 3.5 交易頁（`transactions.page`）

- 存檔後先記住一筆「待高亮」：`{ dto, scroll }`。
  - 表單新增：`scroll = false`，只高亮、不捲動，避免和連續記帳的焦點打架（Q13）。
  - 編輯對話框存檔：`scroll = true`。
  - 對話框回傳 `'stale'` 時只重新載入。
- 清單請求完成時處理這筆待高亮（只處理一次）：
  - 清單裡有這一筆 → 設定 `highlight`。
  - 沒有，而且 `dto.budgetMonth` 不等於目前的月份 → 提示「已記錄到 2026/11，目前清單看不到」。
  - 沒有，月份相同（被篩選擋掉）→ 提示「已儲存，但不符合目前的篩選條件」。
  - 沒有待高亮的時候（換月份、改篩選、刪除後重新載入）→ 清掉 `highlight`，避免舊的高亮在新資料上重播。
- 提示不放「前往」按鈕（Q11）。

## 4. 被否決的方案

- **後端加 `sort` 參數**：資料一次只有一個月、而且都已經載入，前端排序不用打 API、切換也是即時的。等將來改成分頁時才有需要。
- **金額依帶正負號的數值排序**：最大筆的支出和最大筆的收入會被分到兩端；要分收支，用分類篩選就可以。
- **偏好放在 URL query param**：從側邊選單進頁面時會回到預設，等於沒有記住。
- **偏好存到後端**：要新增 API 和 migration，對一個閱讀偏好來說成本太高。
- **新增後也捲動**：表單會把焦點放回金額欄，捲動後一打字畫面就跳回去。
- **窄螢幕顯示精簡版表頭**：會破壞兩行卡片的版面。
- **高亮用計時器移除 class**：CSS animation 跑完就會恢復原樣，不用管理計時器；需要處理的只有「DOM 重建時動畫重播」這件事，見 3.3、3.5。
- **自動切換到那筆所在的月份**：一次補記好幾筆時，會一直被打斷。

## 5. 影響範圍

- 新增：`features/transactions/transaction-sort.ts`、`transaction-sort-preference.ts`，以及兩者的 spec。
- 修改：`transaction-list.{ts,html,scss,spec.ts}`、`edit-transaction-dialog.{ts,spec.ts}`、`transactions.page.{ts,html,spec.ts}`。
- 不受影響：後端、MCP tool、匯出、報表頁。

## 6. 測試

- 純函式：各種排序方向、同一天的次序、金額用絕對值、金額相同時的次序、無法解析的字串退回預設。
- 偏好 service：預設值、`set` 會寫入、重建 service 讀得回來、存的值壞掉時退回預設。
- 清單：
  - 預設依日期升冪。
  - 點表頭會切換排序，並寫入偏好。
  - 窄螢幕選單會改變排序。
  - 改變偏好後，畫面上的排序跟著變。
  - `highlight` 對應的那一列有 class；`scroll` 決定要不要呼叫 `scrollIntoView`。
  - 改變排序時清掉高亮。
- 對話框：存檔時以 dto 關閉。
- 頁面：
  - 新增後清單有那一筆 → 高亮、不捲動。
  - 編輯後 → 高亮並捲動。
  - 存到別的月份、被篩選擋掉 → 顯示對應的提示。
  - 換月份後清掉高亮。

## 7. 排除

後端排序參數、伺服器端的偏好、提示裡的「前往」按鈕、其他欄位的排序、高亮刪除操作。
