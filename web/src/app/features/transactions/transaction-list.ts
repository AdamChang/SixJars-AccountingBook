import {
  ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, effect, inject, input, linkedSignal, output,
} from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatIconModule } from '@angular/material/icon';
import { MatSelectModule } from '@angular/material/select';
import { MatSortModule, Sort } from '@angular/material/sort';
import { MatTableModule } from '@angular/material/table';
import { BookDto, TagDto, TransactionDto } from '../../core/api/dto';
import { recordedByAgent } from '../../shared/agent-origin';
import { formatAmount } from '../../shared/money';
import { TagChip } from '../../shared/tag-chip';
import { sortTags } from '../../shared/tags';
import { KIND_RULES, NOT_EDITABLE_MESSAGE, categoryLabel, isLocked } from './transaction-rules';
import { TransactionSort, parseSort, serializeSort, sortTransactions } from './transaction-sort';
import { TransactionSortPreference } from './transaction-sort-preference';

// 窄螢幕看不到表頭，用選單提供同樣的四種排序
const SORT_OPTIONS = [
  { value: 'date-desc', label: '日期 新→舊' },
  { value: 'date-asc', label: '日期 舊→新' },
  { value: 'amount-desc', label: '金額 大→小' },
  { value: 'amount-asc', label: '金額 小→大' },
] as const;

// 存檔後要標示的那一筆；scroll 只在編輯後為 true，新增時不捲動以免和連續記帳的焦點打架
export interface TransactionHighlight { id: string; scroll: boolean }

interface TransactionRow {
  dto: TransactionDto;
  date: string;
  kindLabel: string;
  accountText: string;
  categoryText: string;
  amountText: string;
  note: string;
  tags: TagDto[];
  negative: boolean;
  locked: boolean;
  // 不是鎖帳、而是這個類型不能在 Web 編輯時的說明；可編輯時為 null
  notEditableReason: string | null;
  byAgent: boolean;
  createdVia: string | null;
}

@Component({
  selector: 'app-transaction-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatButtonModule, MatIconModule, MatSelectModule, MatSortModule, MatTableModule, TagChip],
  templateUrl: './transaction-list.html',
  styleUrl: './transaction-list.scss',
})
export class TransactionList {
  readonly transactions = input.required<TransactionDto[]>();
  readonly book = input.required<BookDto>();
  // 條件已經顯示在選單上，空清單只需要說明是被篩選掉的（transaction filters Q9、F4）
  readonly filtered = input(false);
  readonly highlight = input<TransactionHighlight | null>(null);
  readonly edit = output<TransactionDto>();
  readonly remove = output<TransactionDto>();

  private readonly preference = inject(TransactionSortPreference);
  protected readonly sort = this.preference.sort;
  protected readonly sortValue = computed(() => serializeSort(this.sort()));
  protected readonly sortOptions = SORT_OPTIONS;
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);

  // 以 highlight 物件本身為 source：新物件（即使是同一筆）就重新套用；
  // 改排序時清掉，因為列會重建、動畫會重播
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

  protected readonly columns = ['date', 'kind', 'account', 'category', 'amount', 'note', 'actions'];
  protected readonly emptyMessage = computed(() => this.filtered() ? '這個月沒有符合篩選條件的交易' : '這個月還沒有交易');

  protected readonly rows = computed<TransactionRow[]>(() => {
    const book = this.book();
    const accountName = (id: string | null) => book.accounts.find(account => account.id === id)?.name ?? '';
    const fundName = (id: string) => book.planningFunds.find(fund => fund.id === id)?.name ?? '';
    return sortTransactions(this.transactions(), this.sort()).map(dto => {
      const rule = KIND_RULES[dto.kind];
      const account = accountName(dto.accountId);
      const counter = dto.counterAccountId === null ? null : accountName(dto.counterAccountId);
      // 沒有對方帳戶（例如入新資金沒有轉出）或這個類型沒有方向時，只顯示主帳戶
      let accountText = account;
      if (counter !== null && rule.flow === 'accountToCounter') {
        accountText = `${account} → ${counter}`;
      } else if (counter !== null && rule.flow === 'counterToAccount') {
        accountText = `${counter} → ${account}`;
      } else if (dto.kind === 'BalanceAdjustment' && dto.planningFundId !== null) {
        // 財務規劃帳戶的調整只是掛在現金帳戶、沒有分錄，顯示真正被調整的信封
        accountText = fundName(dto.planningFundId);
      }
      return {
        dto,
        // 直接切字串，不經 Date，避免時區位移
        date: dto.date.slice(5).replace('-', '/'),
        kindLabel: rule.label,
        accountText,
        categoryText: categoryLabel(book.categories, dto.categoryId),
        amountText: formatAmount(dto.amount),
        note: dto.note ?? '',
        // 標籤放在備註欄、備註文字之前，依標籤的設定排序（F9）；封存的也顯示
        tags: sortTags(book.tags, dto.tagIds),
        // 出資金存的是正數，但錢是從財務規劃帳戶流出，比照支出顯示紅字
        negative: dto.amount < 0 || dto.kind === 'FundWithdrawal',
        locked: isLocked(dto.date, book.lockDate),
        notEditableReason: rule.webEditable ? null : NOT_EDITABLE_MESSAGE,
        byAgent: recordedByAgent(dto),
        createdVia: dto.createdVia ?? null,
      };
    });
  });

  // MatSort 只當 UI；資料由 rows 依偏好排序。matSortDisableClear 下不會有空方向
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
    this.flashId.set(null);
  }

  protected onRowClick(row: TransactionRow): void {
    if (!row.locked && row.notEditableReason === null) {
      this.edit.emit(row.dto);
    }
  }

  protected onDelete(event: Event, row: TransactionRow): void {
    // 刪除按鈕在列內，不能同時觸發列的編輯
    event.stopPropagation();
    this.remove.emit(row.dto);
  }
}
