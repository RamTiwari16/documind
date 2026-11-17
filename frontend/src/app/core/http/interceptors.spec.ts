import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { AuthSession } from '../auth/auth-session';
import { TokenStore } from '../auth/token-store';
import { ApiError } from './api-error';
import { authInterceptor } from './auth.interceptor';
import { CORRELATION_HEADER, correlationInterceptor } from './correlation.interceptor';
import { errorInterceptor } from './error.interceptor';

const REFRESHED = {
  accessToken: 'new-token',
  tokenType: 'Bearer',
  expiresIn: 900,
  user: {
    id: '1',
    email: 'a@x.test',
    displayName: 'Ada',
    role: 'Viewer',
    department: 'IT',
    language: 'en',
  },
};

function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(
        withInterceptors([correlationInterceptor, errorInterceptor, authInterceptor]),
      ),
      provideHttpClientTesting(),
      provideRouter([]),
    ],
  });
  const router = TestBed.inject(Router);
  return {
    http: TestBed.inject(HttpClient),
    controller: TestBed.inject(HttpTestingController),
    tokens: TestBed.inject(TokenStore),
    session: TestBed.inject(AuthSession),
    navigate: vi.spyOn(router, 'navigate').mockResolvedValue(true),
  };
}

const unauthorized = { status: 401, statusText: 'Unauthorized' };

describe('authInterceptor', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  describe('which requests get the token', () => {
    it("adds it to this app's API calls", () => {
      const { http, controller, tokens } = setup();
      tokens.set('t-1');

      http.get('/api/me').subscribe();

      expect(controller.expectOne('/api/me').request.headers.get('Authorization')).toBe(
        'Bearer t-1',
      );
    });

    it('sends no header while nobody is signed in', () => {
      const { http, controller } = setup();

      http.get('/api/me').subscribe({ error: () => undefined });

      expect(controller.expectOne('/api/me').request.headers.has('Authorization')).toBe(false);
    });

    it.each([
      'https://evil.test/api/me',
      '//evil.test/api/me',
      '/apix',
      '/assets/logo.svg',
      '/api/../etc/passwd',
    ])('never adds it to %s', (url) => {
      const { http, controller, tokens } = setup();
      tokens.set('t-1');

      http.get(url).subscribe({ error: () => undefined });

      const request = controller.expectOne((r) => r.url === url);
      expect(request.request.headers.has('Authorization')).toBe(false);
      request.flush(null);
    });

    it.each(['/api/auth/login', '/api/auth/refresh', '/api/auth/logout'])(
      'does not add it to %s',
      (url) => {
        const { http, controller, tokens } = setup();
        tokens.set('t-1');

        http.post(url, null).subscribe({ error: () => undefined });

        expect(controller.expectOne(url).request.headers.has('Authorization')).toBe(false);
      },
    );
  });

  describe('an expired token (401)', () => {
    it('refreshes once and replays the request once with the new token', () => {
      const { http, controller, tokens } = setup();
      tokens.set('old');
      let body: unknown;
      http.get('/api/me').subscribe((b) => (body = b));

      controller.expectOne('/api/me').flush(null, unauthorized);
      controller.expectOne('/api/auth/refresh').flush(REFRESHED);
      const replay = controller.expectOne('/api/me');
      expect(replay.request.headers.get('Authorization')).toBe('Bearer new-token');
      replay.flush({ ok: true });

      expect(body).toEqual({ ok: true });
      expect(tokens.token()).toBe('new-token');
    });

    it('makes exactly ONE refresh when ten requests fail together, and replays each of them once', () => {
      const { http, controller, tokens } = setup();
      tokens.set('old');
      const results: unknown[] = [];
      for (let i = 0; i < 10; i++) {
        http.get(`/api/items/${i}`).subscribe((b) => results.push(b));
      }

      for (const request of controller.match((r) => r.url.startsWith('/api/items/'))) {
        request.flush(null, unauthorized);
      }
      controller.expectOne('/api/auth/refresh').flush(REFRESHED);
      const replays = controller.match((r) => r.url.startsWith('/api/items/'));
      expect(replays).toHaveLength(10);
      for (const replay of replays) {
        expect(replay.request.headers.get('Authorization')).toBe('Bearer new-token');
        replay.flush({ url: replay.request.url });
      }

      expect(results).toHaveLength(10);
    });

    it('does not refresh again for a request that failed with a token that has already been replaced', () => {
      const { http, controller, tokens } = setup();
      tokens.set('old');
      http.get('/api/a').subscribe();
      http.get('/api/b').subscribe();

      controller.expectOne('/api/a').flush(null, unauthorized);
      controller.expectOne('/api/auth/refresh').flush(REFRESHED);
      // /api/b was sent with the old token and fails only now, after the refresh finished.
      controller.expectOne('/api/b').flush(null, unauthorized);

      controller.expectNone('/api/auth/refresh');
      const replays = controller.match((r) => r.url === '/api/a' || r.url === '/api/b');
      expect(replays.map((r) => r.request.headers.get('Authorization'))).toEqual([
        'Bearer new-token',
        'Bearer new-token',
      ]);
      replays.forEach((r) => r.flush(null));
    });

    it('ends the session and passes the error on when the replay is refused too', () => {
      const { http, controller, tokens, navigate } = setup();
      tokens.set('old');
      let failure: unknown;
      http.get('/api/me').subscribe({ error: (e: unknown) => (failure = e) });

      controller.expectOne('/api/me').flush(null, unauthorized);
      controller.expectOne('/api/auth/refresh').flush(REFRESHED);
      controller.expectOne('/api/me').flush(null, unauthorized);
      controller.expectNone('/api/auth/refresh');

      expect(failure).toBeInstanceOf(ApiError);
      expect(tokens.token()).toBeNull();
      expect(navigate).toHaveBeenCalledWith(['/login'], expect.anything());
    });

    it('sends the user to the login page, without replaying, when the refresh is refused', () => {
      const { http, controller, tokens, navigate } = setup();
      tokens.set('old');
      let failure: unknown;
      http.get('/api/me').subscribe({ error: (e: unknown) => (failure = e) });

      controller.expectOne('/api/me').flush(null, unauthorized);
      controller.expectOne('/api/auth/refresh').flush(null, unauthorized);
      controller.expectNone('/api/me');

      expect((failure as ApiError).status).toBe(401);
      expect(tokens.token()).toBeNull();
      expect(navigate).toHaveBeenCalledWith(['/login'], expect.anything());
    });

    it('keeps the session when the refresh fails only because the network is down', () => {
      const { http, controller, tokens, session, navigate } = setup();
      tokens.set('old');
      session.login('a@x.test', 'pw').subscribe();
      controller.expectOne('/api/auth/login').flush(REFRESHED);
      let failure: unknown;
      http.get('/api/me').subscribe({ error: (e: unknown) => (failure = e) });

      controller.expectOne('/api/me').flush(null, unauthorized);
      controller.expectOne('/api/auth/refresh').error(new ProgressEvent('error'));

      expect((failure as ApiError).status).toBe(401);
      expect(session.isAuthenticated()).toBe(true);
      expect(navigate).not.toHaveBeenCalled();
    });

    it.each(['/api/auth/login', '/api/auth/refresh', '/api/auth/logout'])(
      'does not try to recover a 401 from %s',
      (url) => {
        const { http, controller } = setup();

        http.post(url, null).subscribe({ error: () => undefined });
        controller.expectOne(url).flush(null, unauthorized);

        controller.expectNone('/api/auth/refresh');
      },
    );

    it('does not refresh for a request that carried no token: nobody is signed in, so there is no session to renew', () => {
      const { http, controller } = setup();
      let failure: unknown;

      http.get('/api/me').subscribe({ error: (e: unknown) => (failure = e) });
      controller.expectOne('/api/me').flush(null, unauthorized);

      controller.expectNone('/api/auth/refresh'); // a refresh here would sign a signed-out client back in
      expect((failure as ApiError).status).toBe(401);
    });

    it('does not try to recover a 401 from another origin', () => {
      const { http, controller } = setup();

      http.get('https://other.test/api/me').subscribe({ error: () => undefined });
      controller.expectOne('https://other.test/api/me').flush(null, unauthorized);

      controller.expectNone('/api/auth/refresh');
    });
  });

  it.each([400, 403, 404, 409, 429, 500, 502])(
    'leaves a %i alone: no refresh, no replay',
    (status) => {
      const { http, controller, tokens } = setup();
      tokens.set('t');
      let failure: unknown;
      http.get('/api/me').subscribe({ error: (e: unknown) => (failure = e) });

      controller.expectOne('/api/me').flush(null, { status, statusText: 'No' });

      controller.expectNone('/api/auth/refresh');
      expect((failure as ApiError).status).toBe(status);
      expect(tokens.token()).toBe('t');
    },
  );
});

describe('errorInterceptor', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('makes an ApiError of an API failure, with the server message and code', () => {
    const { http, controller } = setup();
    let failure: unknown;
    http.get('/api/folders').subscribe({ error: (e: unknown) => (failure = e) });

    controller
      .expectOne('/api/folders')
      .flush(
        { detail: 'No such folder.', code: 'Folder.NotFound', correlationId: 'c-1' },
        { status: 404, statusText: 'Not Found' },
      );

    expect(failure).toBeInstanceOf(ApiError);
    expect(failure).toMatchObject({
      status: 404,
      code: 'Folder.NotFound',
      message: 'No such folder.',
      correlationId: 'c-1',
    });
  });

  it('does not touch a failure from another origin', () => {
    const { http, controller } = setup();
    let failure: unknown;
    http.get('https://other.test/x').subscribe({ error: (e: unknown) => (failure = e) });

    controller.expectOne('https://other.test/x').flush(null, { status: 500, statusText: 'No' });

    expect(failure).not.toBeInstanceOf(ApiError);
  });
});

describe('correlationInterceptor', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('gives each API call an id the server accepts (1 to 64 of A-Z a-z 0-9 . _ -)', () => {
    const { http, controller } = setup();

    http.get('/api/a').subscribe();
    http.get('/api/b').subscribe();

    const ids = [controller.expectOne('/api/a'), controller.expectOne('/api/b')].map((r) =>
      r.request.headers.get(CORRELATION_HEADER),
    );
    expect(ids[0]).toMatch(/^[A-Za-z0-9._-]{1,64}$/);
    expect(ids[1]).toMatch(/^[A-Za-z0-9._-]{1,64}$/);
    expect(ids[0]).not.toBe(ids[1]);
  });

  it('keeps one id for a request and its replay after a 401', () => {
    const { http, controller, tokens } = setup();
    tokens.set('old');
    http.get('/api/me').subscribe();

    const first = controller.expectOne('/api/me');
    const id = first.request.headers.get(CORRELATION_HEADER);
    first.flush(null, unauthorized);
    controller.expectOne('/api/auth/refresh').flush(REFRESHED);
    const replay = controller.expectOne('/api/me');

    expect(replay.request.headers.get(CORRELATION_HEADER)).toBe(id);
    replay.flush(null);
  });

  it('does not add the header to another origin', () => {
    const { http, controller } = setup();

    http.get('https://other.test/x').subscribe();

    expect(
      controller.expectOne('https://other.test/x').request.headers.has(CORRELATION_HEADER),
    ).toBe(false);
  });
});
