import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable, toSignal } from '@angular/core/rxjs-interop';
import { MatButtonModule } from '@angular/material/button';
import { MatDialog } from '@angular/material/dialog';
import { MatIconModule } from '@angular/material/icon';
import { MatSelectModule } from '@angular/material/select';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { EMPTY, catchError, filter, map, switchMap, tap } from 'rxjs';
import { BookDto, TransactionDto } from '../../core/api/dto';
import { TransactionApi } from '../../core/api/transaction-api';
import { CurrentBook } from '../../core/book/current-book';
import { ApiError } from '../../core/errors/api-error';
import { CONFLICT_MESSAGE, LOCKED_MESSAGE, NOT_FOUND_MESSAGE } from '../../core/errors/messages';
import { Notifier } from '../../core/errors/notifier';
import { confirm } from '../../shared/confirm-dialog';
import { budgetMonthOf, formatBudgetMonth, parseBudgetMonth } from '../../shared/dates';
import { formatAmount } from '../../shared/money';
import { MonthNav } from '../../shared/month-nav';
import { EditTransactionDialogResult, editTransaction } from './edit-transaction-dialog';
import { TransactionForm } from './transaction-form';
import { TransactionHighlight, TransactionList } from './transaction-list';
import { KIND_RULES } from './transaction-rules';

// query param 不存在時為 null
function queryParam(route: ActivatedRoute, name: string) {
  return toSignal(route.queryParamMap.pipe(map(params => params.get(name))), { requireSync: true });
}

const SAVED_BUT_FILTERED_MESSAGE = '已儲存，但不符合目前的篩選條件';

const bySortOrder = (a: { sortOrder: number }, b: { sortOrder: number }) => a.sortOrder - b.sortOrder;

@Component({
  selector: 'app-transactions-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatButtonModule, MatIconModule, MatSelectModule, RouterLink, MonthNav, TransactionForm, TransactionList],
  templateUrl: './transactions.page.html',
  styleUrl: './transactions.page.scss',
})
export class TransactionsPage {
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly transactionApi = inject(TransactionApi);
  private readonly currentBook = inject(CurrentBook);
  private readonly notifier = inject(Notifier);
  private readonly dialog = inject(MatDialog);
  private readonly destroyRef = inject(DestroyRef);

  private readonly bookId = toSignal(this.route.paramMap.pipe(map(params => params.get('bookId')!)), {
    requireSync: true,
  });
  // 網址的 month 不合法時退回今天所在的月份，不讓頁面壞掉
  protected readonly month = toSignal(
    this.route.queryParamMap.pipe(map(params => parseBudgetMonth(params.get('month')) ?? budgetMonthOf(new Date()))),
    { requireSync: true },
  );
  // 篩選只篩當月，換月份時保留（tags F8、transaction filters Q5）。
  // 送給後端、選單綁定、判斷有沒有在篩選，都只看「有效選項」：對不到帳本選項的 query param 等於沒有這個條件（Q11、F2）
  private readonly tagQuery = queryParam(this.route, 'tag');
  // 含已封存的標籤，才篩得到舊交易
  protected readonly tagOptions = computed(() => [...(this.currentBook.book()?.tags ?? [])].sort(bySortOrder));
  protected readonly filterTag = computed(() => this.tagOptions().find(tag => tag.id === this.tagQuery()) ?? null);
  private readonly categoryQuery = queryParam(this.route, 'category');
  // 只列主分類（Q1），含已封存的（Q7）
  private readonly mainCategories = computed(() =>
    (this.currentBook.book()?.categories ?? []).filter(category => category.parentId === null).sort(bySortOrder));
  // 收入、支出各一組（Q2、Q12）；沒有分類的那一組不畫
  protected readonly categoryGroups = computed(() =>
    [
      { label: '收入', categories: this.mainCategories().filter(category => category.kind === 'Income') },
      { label: '支出', categories: this.mainCategories().filter(category => category.kind === 'Expense') },
    ].filter(group => group.categories.length > 0));
  // 子分類的 id 也對不到，等於沒有篩選（F3）
  protected readonly filterCategory = computed(() =>
    this.mainCategories().find(category => category.id === this.categoryQuery()) ?? null);
  private readonly accountQuery = queryParam(this.route, 'account');
  // 平鋪、依設定頁的順序（Q13），含已封存的（Q7）
  protected readonly accountOptions = computed(() => [...(this.currentBook.book()?.accounts ?? [])].sort(bySortOrder));
  protected readonly filterAccount = computed(() =>
    this.accountOptions().find(account => account.id === this.accountQuery()) ?? null);
  protected readonly hasFilter = computed(() =>
    this.filterTag() !== null || this.filterCategory() !== null || this.filterAccount() !== null);
  private readonly reload = signal(0);
  // 只影響窄螢幕：手機主要用來查紀錄，新增表單預設收合；寬螢幕一律展開（見 scss）
  protected readonly formOpen = signal(false);

  // 表單只在初始化／切換類型時套用規則，換帳本必須重建；用 @for 以 book.id 為 key 達成
  protected readonly currentBookAsList = computed(() => {
    const book = this.currentBook.book();
    return book ? [book] : [];
  });

  // 新建立的帳本沒有帳戶（或全部封存），表單無從選起：提示先到設定頁新增（spec F6）
  protected readonly noActiveAccount = computed(() => {
    const book = this.currentBook.book();
    return book !== undefined && !book.accounts.some(account => account.archivedAt === null);
  });

  // 存檔後等清單重新載入完成，再決定高亮或提示；載入失敗時留到下次載入再處理
  private pendingHighlight: { dto: TransactionDto; scroll: boolean } | null = null;
  protected readonly highlight = signal<TransactionHighlight | null>(null);

  // 載入失敗時 interceptor 已通知，保留上一次的清單
  protected readonly transactions = toSignal(
    toObservable(computed(() => ({
      bookId: this.bookId(),
      month: this.month(),
      filter: { tagId: this.filterTag()?.id, categoryId: this.filterCategory()?.id, accountId: this.filterAccount()?.id },
      reload: this.reload(),
    }))).pipe(
      switchMap(({ bookId, month, filter }) => this.transactionApi.list(bookId, month, filter).pipe(
        tap(list => this.resolveHighlight(list, month)),
        catchError(() => EMPTY),
      )),
    ),
    { initialValue: [] as TransactionDto[] },
  );

  protected changeMonth(month: number): void {
    void this.router.navigate([], { relativeTo: this.route, queryParams: { month }, queryParamsHandling: 'merge' });
  }

  // 月份是正在看的位置，不算篩選條件（Q14）
  protected clearFilters(): void {
    void this.router.navigate([], {
      relativeTo: this.route, queryParams: { tag: null, category: null, account: null }, queryParamsHandling: 'merge',
    });
  }

  // null 時移除該 query param（F8）
  protected changeFilter(name: 'tag' | 'category' | 'account', id: string | null): void {
    void this.router.navigate([], { relativeTo: this.route, queryParams: { [name]: id }, queryParamsHandling: 'merge' });
  }

  // 頂端表單只負責新增
  // 新增只高亮、不捲動：表單把焦點放回金額欄，捲走會和連續記帳打架
  protected onSaved(dto: TransactionDto): void {
    this.reloadWithHighlight(dto, false);
  }

  // 換帳本或月份時 MatDialog 預設隨導覽關閉
  protected edit(book: BookDto, transaction: TransactionDto): void {
    editTransaction(this.dialog, { book, transaction })
      .pipe(filter((result): result is EditTransactionDialogResult => result !== undefined), takeUntilDestroyed(this.destroyRef))
      .subscribe(result => result === 'stale' ? this.reloadList() : this.reloadWithHighlight(result, true));
  }

  protected remove(transaction: TransactionDto): void {
    const bookId = this.bookId();
    const message =
      `確定要刪除 ${transaction.date} ${KIND_RULES[transaction.kind].label} ${formatAmount(transaction.amount)}？`;
    confirm(this.dialog, message)
      .pipe(
        filter(confirmed => confirmed),
        switchMap(() => this.transactionApi.delete(bookId, transaction.id, transaction.version)),
        takeUntilDestroyed(this.destroyRef),
      )
      .subscribe({
        next: () => {
          this.notifier.show('已刪除');
          this.reloadList();
        },
        error: (error: ApiError) => this.onDeleteFailed(transaction, error),
      });
  }

  // 通用錯誤（離線、XSRF、401）已由 interceptor 處理
  private onDeleteFailed(transaction: TransactionDto, error: ApiError): void {
    switch (error.kind) {
      case 'conflict':
        this.notifier.show(CONFLICT_MESSAGE);
        this.reloadList();
        break;
      case 'notFound':
        this.notifier.show(NOT_FOUND_MESSAGE);
        this.reloadList();
        break;
      case 'domain':
        this.notifier.show(error.code === 'locked' ? LOCKED_MESSAGE : error.message);
        break;
    }
  }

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

  private reloadList(): void {
    this.reload.update(count => count + 1);
  }
}
