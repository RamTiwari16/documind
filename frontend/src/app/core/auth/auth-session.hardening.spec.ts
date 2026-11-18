import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import type { AuthResponse } from '../../shared/api/models';
import { AuthSession, REFRESH_CONFLICT_DELAY_MS, RESTORE_TIMEOUT_MS } from './auth-session';
import { TokenStore } from './token-store';

const ADMIN: AuthResponse = {
  accessToken: 'token-1',
  tokenType: 'Bearer',
  expiresIn: 900,
  user: {
    id: '11111111-1111-1111-1111-111111111111',
    email: 'a@x.test',
    displayName: 'Ada',
    role: 'Admin',
    department: 'IT',
    language: 'en',
  },
};

// Found in review: a refresh that finishes after sign-out, two tabs presenting one refresh token, a start-up refresh that never answers,
// and a sign-out that silently failed.
describe('AuthSession: hardening', () => {
  let http: HttpTestingController;
  let session: AuthSession;
  let tokens: TokenStore;

  function configure(restoreTimeoutMs = 10_000) {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: REFRESH_CONFLICT_DELAY_MS, useValue: 50 },
        { provide: RESTORE_TIMEOUT_MS, useValue: restoreTimeoutMs },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    session = TestBed.inject(AuthSession);
    tokens = TestBed.inject(TokenStore);
  }

  afterEach(() => {
    vi.useRealTimers();
    delete (navigator as unknown as Record<string, unknown>)['locks'];
    http.verify();
  });

  describe('a refresh that finishes after the session ended', () => {
    beforeEach(() => configure());

    it('does not bring the session back (a sign-out while the refresh was on its way)', () => {
      let failure: unknown;
      session.refresh().subscribe({ error: (e: unknown) => (failure = e) });
      const pending = http.expectOne('/api/auth/refresh');

      session.endSession(); // the user signs out meanwhile
      pending.flush(ADMIN);

      expect(failure).toMatchObject({ status: 401 });
      expect(tokens.token()).toBeNull();
      expect(session.isAuthenticated()).toBe(false);
    });

    it('starts a fresh request for a refresh asked for after the session ended, not the old one', () => {
      session.refresh().subscribe({ error: () => undefined });
      const first = http.expectOne('/api/auth/refresh');
      session.endSession();

      session.refresh().subscribe();
      const second = http.expectOne('/api/auth/refresh');
      first.flush(ADMIN);
      second.flush({ ...ADMIN, accessToken: 'token-2' });

      expect(tokens.token()).toBe('token-2');
    });

    it('does not end a newer session because an older refresh failed', () => {
      session.refresh().subscribe({ error: () => undefined });
      const old = http.expectOne('/api/auth/refresh');
      session.endSession();
      session.login('a@x.test', 'pw').subscribe();
      http.expectOne('/api/auth/login').flush(ADMIN);

      old.flush(null, { status: 401, statusText: 'Unauthorized' });

      expect(session.isAuthenticated()).toBe(true);
    });
  });

  describe('tabs (a Web Lock around the refresh)', () => {
    /** The behaviour of navigator.locks for one name: one holder at a time, the others wait their turn. */
    function installLocks() {
      let queue: Promise<unknown> = Promise.resolve();
      const requests: string[] = [];
      const locks = {
        request: vi.fn((name: string, _options: unknown, callback: () => Promise<unknown>) => {
          requests.push(name);
          const result = queue.then(() => callback());
          queue = result.catch(() => undefined);
          return result;
        }),
      };
      Object.defineProperty(navigator, 'locks', { value: locks, configurable: true });
      return { locks, requests };
    }

    beforeEach(() => configure());

    it('sends the refresh while holding the lock', async () => {
      const { requests } = installLocks();

      session.refresh().subscribe();
      const request = await vi.waitFor(() => http.expectOne('/api/auth/refresh'));
      request.flush(ADMIN);

      expect(requests).toEqual(['documind-refresh']);
      expect(tokens.token()).toBe('token-1');
    });

    it('lets a second tab refresh only after the first has its answer (so it presents the new cookie, not the old one)', async () => {
      installLocks();
      const otherTab = TestBed.runInInjectionContext(() => new AuthSession());

      session.refresh().subscribe();
      otherTab.refresh().subscribe();
      const first = await vi.waitFor(() => http.expectOne('/api/auth/refresh'));
      await new Promise((resolve) => setTimeout(resolve, 20));
      expect(http.match('/api/auth/refresh')).toHaveLength(0); // the second tab is still waiting for the lock

      first.flush(ADMIN);
      const second = await vi.waitFor(() => http.expectOne('/api/auth/refresh'));
      second.flush({ ...ADMIN, accessToken: 'token-2' });

      expect(tokens.token()).toBe('token-2');
    });

    it('releases the lock when nobody wants the answer any more', async () => {
      installLocks();

      const subscription = session.refresh().subscribe();
      const first = await vi.waitFor(() => http.expectOne('/api/auth/refresh'));
      subscription.unsubscribe();
      first.flush(ADMIN);
      session.endSession();

      session.refresh().subscribe();
      const next = await vi.waitFor(() => http.expectOne('/api/auth/refresh'));
      next.flush(ADMIN);
      expect(tokens.token()).toBe('token-1');
    });

    it('works where the browser has no Web Locks', () => {
      session.refresh().subscribe();

      http.expectOne('/api/auth/refresh').flush(ADMIN);

      expect(tokens.token()).toBe('token-1');
    });
  });

  describe('start-up', () => {
    it('gives up on a refresh that never answers, so the user gets the login page instead of a blank one', async () => {
      configure(100);
      vi.useFakeTimers();
      let finished = false;

      void session.restore().then(() => (finished = true));
      http.expectOne('/api/auth/refresh'); // accepted, never answered
      await vi.advanceTimersByTimeAsync(99);
      expect(finished).toBe(false);
      await vi.advanceTimersByTimeAsync(2);

      expect(finished).toBe(true);
      expect(session.isAuthenticated()).toBe(false);
    });
  });

  describe('signing out', () => {
    beforeEach(() => {
      configure();
      session.login('a@x.test', 'pw').subscribe();
      http.expectOne('/api/auth/login').flush(ADMIN);
    });

    it('says the server was reached when it was, and the session is gone', () => {
      let result: unknown;
      session.logout().subscribe((r) => (result = r));

      http.expectOne('/api/auth/logout').flush(null, { status: 204, statusText: 'No Content' });

      expect(result).toEqual({ reachedServer: true });
      expect(session.signOutIncomplete()).toBe(false);
      expect(session.isAuthenticated()).toBe(false);
    });

    it('says so when the server was NOT reached: this tab forgets, but the refresh cookie may still be valid', () => {
      let result: unknown;
      session.logout().subscribe((r) => (result = r));

      http.expectOne('/api/auth/logout').error(new ProgressEvent('error'));

      expect(result).toEqual({ reachedServer: false });
      expect(session.signOutIncomplete()).toBe(true);
      expect(session.isAuthenticated()).toBe(false);
      expect(tokens.token()).toBeNull();
    });

    it('can try again, and stops saying so once the server has been reached', () => {
      session.logout().subscribe();
      http.expectOne('/api/auth/logout').error(new ProgressEvent('error'));
      expect(session.signOutIncomplete()).toBe(true);

      session.retrySignOut().subscribe();
      http.expectOne('/api/auth/logout').flush(null, { status: 204, statusText: 'No Content' });

      expect(session.signOutIncomplete()).toBe(false);
    });

    it('forgets the warning when somebody signs in again', () => {
      session.logout().subscribe();
      http.expectOne('/api/auth/logout').error(new ProgressEvent('error'));

      session.login('a@x.test', 'pw').subscribe();
      http.expectOne('/api/auth/login').flush(ADMIN);

      expect(session.signOutIncomplete()).toBe(false);
    });
  });
});
