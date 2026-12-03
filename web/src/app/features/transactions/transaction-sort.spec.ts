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
