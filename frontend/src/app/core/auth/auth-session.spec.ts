import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import type { AuthResponse } from '../../shared/api/models';
import { AuthSession, REFRESH_CONFLICT_DELAY_MS } from './auth-session';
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

describe('AuthSession', () => {
  let http: HttpTestingController;
  let session: AuthSession;
  let tokens: TokenStore;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: REFRESH_CONFLICT_DELAY_MS, useValue: 50 },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    session = TestBed.inject(AuthSession);
    tokens = TestBed.inject(TokenStore);
  });

  afterEach(() => {
    vi.useRealTimers();
    http.verify();
  });

  describe('login', () => {
    it('keeps the token in memory and the user in the session', () => {
      let user: unknown;
      session.login('a@x.test', 'pw').subscribe((u) => (user = u));

      const request = http.expectOne('/api/auth/login');
      expect(request.request.method).toBe('POST');
      expect(request.request.body).toEqual({ email: 'a@x.test', password: 'pw' });
      request.flush(ADMIN);

      expect(user).toEqual(ADMIN.user);
      expect(tokens.token()).toBe('token-1');
      expect(session.isAuthenticated()).toBe(true);
      expect(session.role()).toBe('Admin');
    });

    it('stays signed out and passes the error on when the server says 401', () => {
      let failure: unknown;
      session.login('a@x.test', 'wrong').subscribe({ error: (e: unknown) => (failure = e) });

      http
        .expectOne('/api/auth/login')
        .flush({ code: 'Auth.InvalidCredentials' }, { status: 401, statusText: 'Unauthorized' });

      expect(failure).toBeDefined();
      expect(session.isAuthenticated()).toBe(false);
      expect(tokens.token()).toBeNull();
    });
  });

  describe('refresh', () => {
    it('makes ONE request however many callers ask while it is in flight', () => {
      const received: string[] = [];
      for (let i = 0; i < 10; i++) {
        session.refresh().subscribe((token) => received.push(token));
      }

      http.expectOne('/api/auth/refresh').flush(ADMIN);

      expect(received).toEqual(Array(10).fill('token-1'));
      expect(session.isAuthenticated()).toBe(true);
    });

    it('lets a caller that subscribes late, but before the answer was processed, share the same request', () => {
      const first = session.refresh();
      const second = session.refresh();
      expect(second).toBe(first);

      const got: string[] = [];
      first.subscribe((t) => got.push(t));
      http.expectOne('/api/auth/refresh').flush(ADMIN);
      second.subscribe((t) => got.push(t));

      expect(got).toEqual(['token-1', 'token-1']);
    });

    it('starts a new request once the previous one is finished', () => {
      session.refresh().subscribe();
      http.expectOne('/api/auth/refresh').flush(ADMIN);

      session.refresh().subscribe();
      http.expectOne('/api/auth/refresh').flush({ ...ADMIN, accessToken: 'token-2' });

      expect(tokens.token()).toBe('token-2');
    });

    it('retries once after a 409 (another tab won the rotation) and then succeeds', () => {
      vi.useFakeTimers();
      const received: string[] = [];
      session.refresh().subscribe((token) => received.push(token));

      http
        .expectOne('/api/auth/refresh')
        .flush({ code: 'Auth.RefreshConflict' }, { status: 409, statusText: 'Conflict' });
      http.expectNone('/api/auth/refresh');
      vi.advanceTimersByTime(49);
      http.expectNone('/api/auth/refresh');
      vi.advanceTimersByTime(1);
      http.expectOne('/api/auth/refresh').flush({ ...ADMIN, accessToken: 'token-won' });

      expect(received).toEqual(['token-won']);
      expect(session.isAuthenticated()).toBe(true);
    });

    it('gives up after a second 409 and ends the session', () => {
      vi.useFakeTimers();
      tokens.set('old');
      let failure: unknown;
      session.refresh().subscribe({ error: (e: unknown) => (failure = e) });

      http.expectOne('/api/auth/refresh').flush(null, { status: 409, statusText: 'Conflict' });
      vi.advanceTimersByTime(50);
      http.expectOne('/api/auth/refresh').flush(null, { status: 409, statusText: 'Conflict' });
      vi.advanceTimersByTime(1000);
      http.expectNone('/api/auth/refresh');

      expect(failure).toBeDefined();
      expect(tokens.token()).toBeNull();
      expect(session.isAuthenticated()).toBe(false);
    });

    it.each([400, 401, 403])('ends the session when the server answers %i', (status) => {
      tokens.set('old');
      session.refresh().subscribe({ error: () => undefined });

      http.expectOne('/api/auth/refresh').flush(null, { status, statusText: 'No' });

      expect(tokens.token()).toBeNull();
      expect(session.user()).toBeNull();
    });

    it.each([0, 500, 502, 429])(
      'keeps the session when the refresh fails with %i (it may pass)',
      (status) => {
        tokens.set('old');
        session.login('a@x.test', 'pw').subscribe();
        http.expectOne('/api/auth/login').flush(ADMIN);

        session.refresh().subscribe({ error: () => undefined });
        const request = http.expectOne('/api/auth/refresh');
        if (status === 0) {
          request.error(new ProgressEvent('error'));
        } else {
          request.flush(null, { status, statusText: 'No' });
        }

        expect(session.isAuthenticated()).toBe(true);
        expect(tokens.token()).toBe('token-1');
      },
    );
  });

  describe('restore', () => {
    it('signs the user in again from the refresh cookie', async () => {
      const done = session.restore();
      http.expectOne('/api/auth/refresh').flush(ADMIN);
      await done;

      expect(session.isAuthenticated()).toBe(true);
    });

    it.each([401, 500])(
      'leaves the user signed out, without throwing, when the server answers %i',
      async (status) => {
        const navigate = vi.spyOn(TestBed.inject(Router), 'navigate');
        const done = session.restore();
        http.expectOne('/api/auth/refresh').flush(null, { status, statusText: 'No' });
        await done;

        expect(session.isAuthenticated()).toBe(false);
        expect(navigate).not.toHaveBeenCalled();
      },
    );

    it('leaves the user signed out when the network is down', async () => {
      const done = session.restore();
      http.expectOne('/api/auth/refresh').error(new ProgressEvent('error'));
      await done;

      expect(session.isAuthenticated()).toBe(false);
    });
  });

  describe('logout', () => {
    beforeEach(() => {
      session.login('a@x.test', 'pw').subscribe();
      http.expectOne('/api/auth/login').flush(ADMIN);
    });

    it('ends the session on the server and here', () => {
      session.logout().subscribe();

      http.expectOne('/api/auth/logout').flush(null, { status: 204, statusText: 'No Content' });

      expect(session.isAuthenticated()).toBe(false);
      expect(tokens.token()).toBeNull();
    });

    it('still clears the local session when the call fails (a dead network must not leave the user looking signed in)', () => {
      let completed = false;
      session.logout().subscribe({ complete: () => (completed = true) });

      http.expectOne('/api/auth/logout').error(new ProgressEvent('error'));

      expect(completed).toBe(true);
      expect(session.isAuthenticated()).toBe(false);
      expect(tokens.token()).toBeNull();
    });
  });

  describe('expire and redirectToLogin', () => {
    it('forgets the session and goes to the login page remembering where the user was', async () => {
      const router = TestBed.inject(Router);
      const navigate = vi.spyOn(router, 'navigate').mockResolvedValue(true);
      vi.spyOn(router, 'url', 'get').mockReturnValue('/folders/abc?page=2');
      tokens.set('t');

      session.expire();

      expect(tokens.token()).toBeNull();
      expect(navigate).toHaveBeenCalledWith(['/login'], {
        queryParams: { returnUrl: '/folders/abc?page=2' },
      });
    });

    it('does not remember the root or the login page itself', () => {
      const router = TestBed.inject(Router);
      const navigate = vi.spyOn(router, 'navigate').mockResolvedValue(true);
      const url = vi.spyOn(router, 'url', 'get');

      url.mockReturnValue('/');
      session.redirectToLogin();
      expect(navigate).toHaveBeenLastCalledWith(['/login'], { queryParams: {} });

      navigate.mockClear();
      url.mockReturnValue('/login?returnUrl=%2Fchat');
      session.redirectToLogin();
      expect(navigate).not.toHaveBeenCalled();
    });
  });
});
