import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import type { AuthResponse } from '../../shared/api/models';
import { authInterceptor } from '../http/auth.interceptor';
import { errorInterceptor } from '../http/error.interceptor';
import {
  AuthSession,
  REFRESH_CONFLICT_DELAY_MS,
  RESTORE_TIMEOUT_MS,
  SIGN_OUT_TIMEOUT_MS,
} from './auth-session';
import { TokenStore } from './token-store';

const as = (name: string, token: string): AuthResponse => ({
  accessToken: token,
  tokenType: 'Bearer',
  expiresIn: 900,
  user: {
    id: `id-${name}`,
    email: `${name}@x.test`,
    displayName: name,
    role: 'Viewer',
    department: 'IT',
    language: 'en',
  },
});
const ALICE = as('Alice', 'alice-token');
const BOB = as('Bob', 'bob-token');

// Found in review (round 2): a session was not tied to the sign-in, or the request, that started it. A late refresh overwrote the user who
// had signed in since; a late 401 started a refresh that signed a signed-out client back in; a request made for one user was replayed with the
// next user's token; a refresh could turn a tab into another account without the screen knowing.
describe('AuthSession: identity', () => {
  let http: HttpTestingController;
  let session: AuthSession;
  let tokens: TokenStore;

  function configure() {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([errorInterceptor, authInterceptor])),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: REFRESH_CONFLICT_DELAY_MS, useValue: 50 },
        { provide: RESTORE_TIMEOUT_MS, useValue: 100 },
        { provide: SIGN_OUT_TIMEOUT_MS, useValue: 100 },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    session = TestBed.inject(AuthSession);
    tokens = TestBed.inject(TokenStore);
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  }

  const signIn = (who: AuthResponse) => {
    session.login(who.user.email, 'pw').subscribe();
    http.expectOne('/api/auth/login').flush(who);
  };

  beforeEach(() => configure());

  afterEach(() => {
    vi.useRealTimers();
    http.verify();
  });

  describe('a refresh that began before a sign-in', () => {
    it('does not replace the user who signed in meanwhile when it answers late', () => {
      session.refresh().subscribe({ error: () => undefined });
      const late = http.expectOne('/api/auth/refresh'); // the start-up refresh, still waiting
      signIn(BOB);

      late.flush(ALICE);

      expect(session.user()?.displayName).toBe('Bob');
      expect(tokens.token()).toBe('bob-token');
    });

    it('does not end the session of the user who signed in meanwhile when it fails late', () => {
      session.refresh().subscribe({ error: () => undefined });
      const late = http.expectOne('/api/auth/refresh');
      signIn(BOB);

      late.flush(null, { status: 401, statusText: 'Unauthorized' });

      expect(session.isAuthenticated()).toBe(true);
      expect(session.user()?.displayName).toBe('Bob');
    });

    it('starts a fresh request for a refresh asked for after the sign-in, not the old one', () => {
      session.refresh().subscribe({ error: () => undefined });
      const old = http.expectOne('/api/auth/refresh');
      signIn(BOB);

      let token = '';
      session.refresh().subscribe((t) => (token = t));
      const fresh = http.expectOne('/api/auth/refresh');
      old.flush(ALICE);
      fresh.flush({ ...BOB, accessToken: 'bob-token-2' });

      expect(token).toBe('bob-token-2');
      expect(session.user()?.displayName).toBe('Bob');
    });
  });

  describe('the start-up refresh that takes too long', () => {
    it('is discarded when it finally answers, so it cannot sign anybody in over a later login', async () => {
      vi.useFakeTimers();
      const done = session.restore();
      const slow = http.expectOne('/api/auth/refresh');
      await vi.advanceTimersByTimeAsync(101);
      await done;

      signIn(BOB);
      slow.flush(ALICE); // the slow start finally answers

      expect(session.user()?.displayName).toBe('Bob');
    });

    it('is discarded even when nobody signs in afterwards', async () => {
      vi.useFakeTimers();
      const done = session.restore();
      const slow = http.expectOne('/api/auth/refresh');
      await vi.advanceTimersByTimeAsync(101);
      await done;

      slow.flush(ALICE);

      expect(session.isAuthenticated()).toBe(false);
    });
  });

  describe('a refresh that turns out to belong to another account (another tab signed in)', () => {
    it('ends the session in this tab and fails, instead of carrying on as the other person', () => {
      signIn(ALICE);
      let failure: unknown;

      session.refresh().subscribe({ error: (e: unknown) => (failure = e) });
      http.expectOne('/api/auth/refresh').flush(BOB);

      expect(failure).toMatchObject({ status: 401 });
      expect(session.isAuthenticated()).toBe(false);
      expect(tokens.token()).toBeNull();
    });

    it('is a normal refresh when it is the same person', () => {
      signIn(ALICE);

      session.refresh().subscribe();
      http.expectOne('/api/auth/refresh').flush({ ...ALICE, accessToken: 'alice-token-2' });

      expect(session.user()?.displayName).toBe('Alice');
      expect(tokens.token()).toBe('alice-token-2');
    });
  });

  describe('the epoch', () => {
    it('changes with a sign-in, a sign-out and an account switch, and not with an ordinary refresh', () => {
      const start = session.epoch();

      signIn(ALICE);
      const afterLogin = session.epoch();
      session.refresh().subscribe();
      http.expectOne('/api/auth/refresh').flush({ ...ALICE, accessToken: 't2' });
      const afterRefresh = session.epoch();
      session.endSession();

      expect(afterLogin).toBeGreaterThan(start);
      expect(afterRefresh).toBe(afterLogin);
      expect(session.epoch()).toBeGreaterThan(afterRefresh);
    });
  });

  describe('a request that was made under an earlier sign-in', () => {
    it('is not refreshed for, and not replayed, when its 401 arrives after the user signed out', () => {
      signIn(ALICE);
      const client = TestBed.inject(HttpClient);
      let failure: unknown;
      client.get('/api/me').subscribe({ error: (e: unknown) => (failure = e) });
      const late = http.expectOne('/api/me');

      session.endSession(); // she signs out
      late.flush(null, { status: 401, statusText: 'Unauthorized' });

      http.expectNone('/api/auth/refresh'); // a refresh here would sign the client back in with a cookie that may still be live
      http.expectNone('/api/me');
      expect(failure).toMatchObject({ status: 401 });
      expect(session.isAuthenticated()).toBe(false);
    });

    it("is not replayed with the next user's token when somebody else has signed in meanwhile", () => {
      signIn(ALICE);
      const client = TestBed.inject(HttpClient);
      let failure: unknown;
      client
        .post('/api/folders/x/documents', { big: 'upload' })
        .subscribe({ error: (e: unknown) => (failure = e) });
      const first = http.expectOne('/api/folders/x/documents');
      expect(first.request.headers.get('Authorization')).toBe('Bearer alice-token');

      session.endSession();
      signIn(BOB);
      first.flush(null, { status: 401, statusText: 'Unauthorized' });

      http.expectNone('/api/folders/x/documents'); // Alice's request was not run again as Bob
      http.expectNone('/api/auth/refresh');
      expect(failure).toMatchObject({ status: 401 });
      expect(tokens.token()).toBe('bob-token');
    });

    it("does not end the next user's session when its replay is refused after the user changed", () => {
      signIn(ALICE);
      const client = TestBed.inject(HttpClient);
      client.get('/api/me').subscribe({ error: () => undefined });
      http.expectOne('/api/me').flush(null, { status: 401, statusText: 'Unauthorized' });
      http.expectOne('/api/auth/refresh').flush({ ...ALICE, accessToken: 'alice-token-2' });
      const replay = http.expectOne('/api/me'); // slow: Alice's second try is still out

      session.endSession();
      signIn(BOB);
      replay.flush(null, { status: 401, statusText: 'Unauthorized' });

      expect(session.user()?.displayName).toBe('Bob');
      expect(session.isAuthenticated()).toBe(true);
      expect(vi.mocked(TestBed.inject(Router).navigate)).not.toHaveBeenCalled();
    });

    it('is still recovered normally when the user has not changed (the epoch is the same across a refresh)', () => {
      signIn(ALICE);
      const client = TestBed.inject(HttpClient);
      let body: unknown;
      client.get('/api/me').subscribe((b) => (body = b));

      http.expectOne('/api/me').flush(null, { status: 401, statusText: 'Unauthorized' });
      http.expectOne('/api/auth/refresh').flush({ ...ALICE, accessToken: 'alice-token-2' });
      const replay = http.expectOne('/api/me');
      expect(replay.request.headers.get('Authorization')).toBe('Bearer alice-token-2');
      replay.flush({ ok: true });

      expect(body).toEqual({ ok: true });
    });
  });

  describe('a request made after the user signed out, while the page is still on screen', () => {
    it('is not refreshed for: a poll that fires during a slow sign-out must not sign the client back in', () => {
      signIn(ALICE);
      session.logout().subscribe();
      http.expectOne('/api/auth/logout'); // the server has not answered yet
      const client = TestBed.inject(HttpClient);
      let failure: unknown;

      client.get('/api/folders/x/documents').subscribe({ error: (e: unknown) => (failure = e) });
      const poll = http.expectOne('/api/folders/x/documents');
      expect(poll.request.headers.has('Authorization')).toBe(false); // nobody is signed in any more
      poll.flush(null, { status: 401, statusText: 'Unauthorized' });

      http.expectNone('/api/auth/refresh'); // the cookie is still live until the server answers: a refresh would use it
      expect(failure).toMatchObject({ status: 401 });
      expect(session.isAuthenticated()).toBe(false);
      expect(tokens.token()).toBeNull();
    });
  });

  describe('several requests that wait on a refresh which turns out to be another account', () => {
    it('send the user to the login page once, not once per request', () => {
      signIn(ALICE);
      const client = TestBed.inject(HttpClient);
      for (let i = 0; i < 3; i++) {
        client.get(`/api/r/${i}`).subscribe({ error: () => undefined });
      }

      for (const request of http.match((r) => r.url.startsWith('/api/r/'))) {
        request.flush(null, { status: 401, statusText: 'Unauthorized' });
      }
      http.expectOne('/api/auth/refresh').flush(BOB); // another tab signed in as somebody else

      expect(vi.mocked(TestBed.inject(Router).navigate)).toHaveBeenCalledTimes(1);
    });
  });

  describe('signing out', () => {
    it('forgets the session at once, before the server has answered', () => {
      signIn(ALICE);

      session.logout().subscribe();

      expect(session.isAuthenticated()).toBe(false);
      expect(tokens.token()).toBeNull();
      http.expectOne('/api/auth/logout'); // still waiting
    });

    it('says the server was not reached when it never answers, after a few seconds', async () => {
      vi.useFakeTimers();
      signIn(ALICE);
      let result: unknown;

      session.logout().subscribe((r) => (result = r));
      const hung = http.expectOne('/api/auth/logout');
      await vi.advanceTimersByTimeAsync(99);
      expect(result).toBeUndefined();
      await vi.advanceTimersByTimeAsync(2);

      expect(hung.cancelled).toBe(true);
      expect(result).toEqual({ reachedServer: false });
      expect(session.signOutIncomplete()).toBe(true);
    });

    it('is signingOut while a sign-out request is on its way, and not after its answer, its failure or its time limit', async () => {
      vi.useFakeTimers();
      signIn(ALICE);
      expect(session.signingOut()).toBe(false);

      session.logout().subscribe();
      const answered = http.expectOne('/api/auth/logout');
      expect(session.signingOut()).toBe(true);
      answered.flush(null, { status: 204, statusText: 'No Content' });
      expect(session.signingOut()).toBe(false);

      session.logout().subscribe();
      http.expectOne('/api/auth/logout').error(new ProgressEvent('error'));
      expect(session.signingOut()).toBe(false);

      session.retrySignOut().subscribe();
      const hung = http.expectOne('/api/auth/logout');
      expect(session.signingOut()).toBe(true);
      await vi.advanceTimersByTimeAsync(101);
      expect(hung.cancelled).toBe(true);
      expect(session.signingOut()).toBe(false);
    });

    it('a slow retry that answers after somebody signed in does not touch their session or set a stale warning', () => {
      session.retrySignOut().subscribe();
      const slow = http.expectOne('/api/auth/logout');
      signIn(BOB);

      slow.error(new ProgressEvent('error'));

      expect(session.isAuthenticated()).toBe(true);
      expect(session.signOutIncomplete()).toBe(false);
    });
  });
});
