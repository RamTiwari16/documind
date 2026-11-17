import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { inject } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { provideMarkdown } from 'ngx-markdown';
import { routes } from './app.routes';
import { AuthSession } from './core/auth/auth-session';
import { errorInterceptor } from './core/http/error.interceptor';
import type { Role } from './shared/api/models';
import { CURRENT_ROLE } from './shared/auth/current-role';

/** The real route table with the real guards (A6). Guards are usability: this shows what the browser does, not what the server allows. */
function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      provideRouter(routes),
      provideMarkdown(),
      { provide: CURRENT_ROLE, useFactory: () => inject(AuthSession).role },
    ],
  });
  vi.spyOn(console, 'warn').mockImplementation(() => undefined);
  return { router: TestBed.inject(Router), http: TestBed.inject(HttpTestingController) };
}

function signIn(role: Role): void {
  TestBed.inject(AuthSession).login('a@x.test', 'pw').subscribe();
  TestBed.inject(HttpTestingController)
    .expectOne('/api/auth/login')
    .flush({
      accessToken: 't',
      tokenType: 'Bearer',
      expiresIn: 900,
      user: {
        id: '1',
        email: 'a@x.test',
        displayName: 'Ada',
        role,
        department: 'IT',
        language: 'en',
      },
    });
}

let harness: RouterTestingHarness | null = null;

/**
 * Navigates in a harness that renders the routes into an outlet, so a page that is allowed really is created (and calls the API), and one
 * that is refused really is not. The calls its start-up makes are answered with empty results, so nothing is left open.
 */
async function go(url: string) {
  const router = TestBed.inject(Router);
  const http = TestBed.inject(HttpTestingController);
  harness ??= await RouterTestingHarness.create();
  await harness.navigateByUrl(url);
  await harness.fixture.whenStable();
  await new Promise((resolve) => setTimeout(resolve, 0));
  const calls = http.match(() => true);
  for (const call of calls) {
    const paged =
      call.request.url.includes('/api/chats') || call.request.url.includes('/api/admin');
    call.flush(paged ? { items: [], page: 1, pageSize: 50, totalCount: 0 } : [], {
      status: 200,
      statusText: 'OK',
    });
  }

  return { url: router.url, calls: calls.map((c) => c.request.url) };
}

/** The title of the page the router ended on (every route of the app names its page). */
function pageTitle(): string | undefined {
  let route = TestBed.inject(Router).routerState.snapshot.root;
  while (route.firstChild) {
    route = route.firstChild;
  }

  return route.routeConfig?.title as string | undefined;
}

describe('the route table', () => {
  afterEach(() => {
    harness = null;
    TestBed.resetTestingModule();
  });

  describe('somebody who is signed out', () => {
    it.each([
      '/chat',
      '/folders',
      '/folders/abc',
      '/admin/users',
      '/admin/audit',
      '/forbidden',
      '/anything',
    ])('is sent to the login page from %s, remembering where they were going', async (url) => {
      setup();

      const result = await go(url);

      expect(result.url).toBe(`/login?returnUrl=${encodeURIComponent(url)}`);
      expect(result.calls).toEqual([]); // not one request: no page was even created
    });

    it('can open the login page', async () => {
      setup();

      expect((await go('/login')).url).toBe('/login');
    });
  });

  describe('a Viewer (A6)', () => {
    it.each(['/admin', '/admin/users', '/admin/permissions', '/admin/audit'])(
      'is told "not allowed" for %s, and no admin page is created or calls the API',
      async (url) => {
        setup();
        signIn('Viewer');

        const result = await go(url);

        expect(result.url).toBe('/forbidden');
        expect(result.calls.filter((c) => c.startsWith('/api/admin'))).toEqual([]);
        expect(result.calls).toEqual([]);
      },
    );

    it('can use the chat and the folders', async () => {
      setup();
      signIn('Viewer');

      expect((await go('/chat')).url).toBe('/chat');
      expect((await go('/folders')).url).toBe('/folders');
    });

    it('is not sent to the login page: it is signed in', async () => {
      setup();
      signIn('Viewer');

      expect((await go('/login')).url).toBe('/chat');
    });
  });

  describe('a Manager', () => {
    it('is kept out of the admin area too', async () => {
      setup();
      signIn('Manager');

      expect((await go('/admin/users')).url).toBe('/forbidden');
    });
  });

  describe('an Admin', () => {
    it.each(['/admin/users', '/admin/permissions', '/admin/audit'])('reaches %s', async (url) => {
      setup();
      signIn('Admin');

      const result = await go(url);

      expect(result.url).toBe(url);
      expect(result.calls.some((c) => c.startsWith('/api/admin') || c === '/api/folders')).toBe(
        true,
      );
    });

    it('lands on the users page from /admin', async () => {
      setup();
      signIn('Admin');

      expect((await go('/admin')).url).toBe('/admin/users');
    });
  });

  it('shows the not-found page for an address that is nothing, to a signed-in user', async () => {
    setup();
    signIn('Viewer');

    const result = await go('/no/such/page');

    expect(result.url).toBe('/no/such/page');
    expect(pageTitle()).toBe('Not found · DocuMind');
  });

  it('shows the forbidden page, not the login page, to a signed-in user who is refused', async () => {
    setup();
    signIn('Viewer');

    await go('/admin/users');

    expect(pageTitle()).toBe('Not allowed · DocuMind');
  });
});
