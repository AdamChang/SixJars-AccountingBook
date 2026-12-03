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
