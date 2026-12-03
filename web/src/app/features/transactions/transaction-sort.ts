import { TransactionDto } from '../../core/api/dto';

export type TransactionSortKey = 'date' | 'amount';
export type TransactionSortDirection = 'asc' | 'desc';
export interface TransactionSort { key: TransactionSortKey; direction: TransactionSortDirection }

// 和後端預設的 OrderBy(Date).ThenBy(Id) 一致
export const DEFAULT_SORT: TransactionSort = { key: 'date', direction: 'asc' };

type Sortable = Pick<TransactionDto, 'id' | 'date' | 'amount'>;

const compareText = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);
// date 是 yyyy-MM-dd、id 是 Guid v7 的小寫 hex，兩者的字串順序都等於時間順序
const byDate = (a: Sortable, b: Sortable) => compareText(a.date, b.date) || compareText(a.id, b.id);
const byAmount = (a: Sortable, b: Sortable) => Math.abs(a.amount) - Math.abs(b.amount) || byDate(a, b);

// 方向套用到整個比較式：同一天、同金額的次序也跟著反轉，降冪時剛記的那筆排在同日最前面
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
