import { Injectable, signal } from '@angular/core';
import { TransactionSort, parseSort, serializeSort } from './transaction-sort';

export const SORT_STORAGE_KEY = 'sixjars.transactions.sort';

// 閱讀偏好：每台瀏覽器各自記住，所有帳本共用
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
// 這是瀏覽器環境的預期狀況，不是程式錯誤：退化成「這次有效、不記住」，不交給全域例外處理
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
