import { TestBed } from '@angular/core/testing';
import { TokenStore } from './token-store';

describe('TokenStore', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('starts without a token, keeps the one it is given and forgets it on clear', () => {
    const store = TestBed.inject(TokenStore);
    expect(store.token()).toBeNull();

    store.set('abc');
    expect(store.token()).toBe('abc');

    store.clear();
    expect(store.token()).toBeNull();
  });

  it('never writes the token to localStorage, sessionStorage or a cookie', () => {
    const local = vi.spyOn(Storage.prototype, 'setItem');
    const cookies = vi.spyOn(document, 'cookie', 'set');
    const store = TestBed.inject(TokenStore);

    store.set('secret-token');
    store.clear();

    expect(local).not.toHaveBeenCalled();
    expect(cookies).not.toHaveBeenCalled();
    expect(JSON.stringify({ ...localStorage })).not.toContain('secret-token');
    expect(JSON.stringify({ ...sessionStorage })).not.toContain('secret-token');
  });

  it('exposes the token read-only', () => {
    const store = TestBed.inject(TokenStore);

    expect('set' in store.token).toBe(false);
  });
});
