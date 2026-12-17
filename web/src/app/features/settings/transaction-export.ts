import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { monthInputToKey, parseBudgetMonth } from '../../shared/dates';

// undefined 表示沒填（不限），null 表示格式錯誤
type MonthBound = number | null | undefined;

// 原生月份欄位只填一半時 value 是空字串，要靠 badInput 分辨，不能默默當成不限；
// 不支援 type=month 的瀏覽器會退回文字框，可能打出 2026-13 這種月份
function readMonth({ value, validity }: HTMLInputElement): MonthBound {
  if (validity.badInput) return null;
  if (value === '') return undefined;
  const key = monthInputToKey(value);
  return key === null ? null : parseBudgetMonth(String(key));
}

// 交易明細下載，可限定歸屬月份範圍（含兩端）；範圍不記住，離開設定頁就清空
@Component({
  selector: 'app-transaction-export',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatButtonModule, MatFormFieldModule, MatInputModule],
  template: `
    <h4>交易明細</h4>
    <p class="hint">依歸屬月份篩選，留空表示不限。</p>
    <div class="row">
      <mat-form-field>
        <mat-label>起始月份</mat-label>
        <input matInput #fromInput type="month" class="export-from" placeholder="yyyy-MM"
          (input)="from.set(read(fromInput))" (blur)="from.set(read(fromInput))" />
      </mat-form-field>
      <mat-form-field>
        <mat-label>結束月份</mat-label>
        <input matInput #toInput type="month" class="export-to" placeholder="yyyy-MM"
          (input)="to.set(read(toInput))" (blur)="to.set(read(toInput))" />
      </mat-form-field>
    </div>
    @if (error(); as message) {
      <p class="error" role="alert">{{ message }}</p>
    }
    <div class="row">
      <a matButton="outlined" [attr.href]="url('csv')" [disabled]="error() !== null" download>交易明細 CSV</a>
      <a matButton="outlined" [attr.href]="url('xlsx')" [disabled]="error() !== null" download>交易明細 Excel</a>
    </div>
  `,
  styles: `
    h4 { margin: 8px 0 4px; font-size: 0.9375rem; }
    .hint { margin: 0 0 8px; color: var(--mat-sys-on-surface-variant); font-size: 0.875rem; }
    .row { display: flex; flex-wrap: wrap; gap: 8px; }
    .error { margin: 0 0 12px; color: var(--mat-sys-error); font-size: 0.875rem; }
  `,
})
export class TransactionExport {
  readonly bookId = input.required<string>();

  protected readonly read = readMonth;
  protected readonly from = signal<MonthBound>(undefined);
  protected readonly to = signal<MonthBound>(undefined);

  // 下載是直接開連結，後端回 400 時使用者看不到原因，所以先在這裡擋下
  protected readonly error = computed(() => {
    const from = this.from();
    const to = this.to();
    if (from === null || to === null) return '請填寫完整的年月，例如 2026-05';
    if (from !== undefined && to !== undefined && to < from) return '結束月份不能早於起始月份';
    return null;
  });

  private readonly query = computed(() => {
    const params = new URLSearchParams();
    const from = this.from();
    const to = this.to();
    if (from) params.set('fromMonth', String(from));
    if (to) params.set('toMonth', String(to));
    return params.size > 0 ? `?${params}` : '';
  });

  // 有錯誤時連 href 都不給，避免用右鍵或新分頁繞過停用狀態
  protected url(extension: 'csv' | 'xlsx'): string | null {
    return this.error() === null ? `/api/books/${this.bookId()}/export/transactions.${extension}${this.query()}` : null;
  }
}
