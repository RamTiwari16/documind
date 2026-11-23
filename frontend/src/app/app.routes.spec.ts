import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { inject } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { By } from '@angular/platform-browser';
import { Observable } from 'rxjs';
import { ChatEvent } from './features/chat/data-access/chat-events';
import { ChatStream } from './features/chat/data-access/chat-stream.service';
import { ChatStore } from './features/chat/data-access/chat.store';
import { ChatPage } from './features/chat/pages/chat.page';
import { provideMarkdown } from 'ngx-markdown';
import { routes } from './app.routes';
import { AuthSession } from './core/auth/auth-session';
import { authGuard } from './core/auth/guards';
import { errorInterceptor } from './core/http/error.interceptor';
import type { Role } from './shared/api/models';
import { CURRENT_ROLE } from './shared/auth/current-role';

/** The real route table with the real guards (A6). Guards are usability: this shows what the browser does, not what the server allows. */
function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      provideRouter(routes, withComponentInputBinding()),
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
      '/settings',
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

  describe('the Settings page (M5 A3)', () => {
    it.each<Role>(['Viewer', 'Manager', 'Admin'])(
      'is open to a %s (no role check): it is created, titled, and asks for the memories of the person',
      async (role) => {
        setup();
        signIn(role);

        const result = await go('/settings');

        expect(result.url).toBe('/settings');
        expect(result.calls).toContain('/api/me/memories');
        expect(pageTitle()).toBe('Settings · DocuMind');
      },
    );

    it('is a lazy child of the signed-in shell, behind the same auth guard as the other pages', () => {
      const shell = routes.find((r) => r.path === '' && r.children !== undefined);
      const settings = shell?.children?.find((r) => r.path === 'settings');

      expect(shell?.canMatch).toContain(authGuard);
      expect(settings).toBeDefined();
      expect(settings?.title).toBe('Settings · DocuMind');
      expect(typeof settings?.loadComponent).toBe('function'); // fetched when first visited, not part of the first download
      expect(settings?.component).toBeUndefined();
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

// ------------------------------------------------------------------------------------------------------- the chat area (review M-1)

/** Counts how many times a stream was abandoned (unsubscribed) without ever emitting. */
class RecordingStream {
  asked = 0;
  unsubscribed = 0;

  send(): Observable<ChatEvent> {
    this.asked++;
    return new Observable<ChatEvent>(() => () => {
      this.unsubscribed++;
    });
  }
}

/** The store the routed chat page was given (its own `store` field: the page is the one place that is certain to see the shell's providers). */
function chatPageOf(page: RouterTestingHarness): ChatPage {
  return page.fixture.debugElement.query(By.directive(ChatPage)).componentInstance as ChatPage;
}

function storeOf(chat: ChatPage): ChatStore {
  return (chat as unknown as { store: ChatStore }).store;
}

describe('the chat area owns its state (review M-1)', () => {
  const CHAT = '3f2c9a1e-5b7d-4c1a-9d0e-2a6b8c4d7e10';
  const messagesUrl = (r: { url: string; method: string }) =>
    r.url === `/api/chats/${CHAT}/messages` && r.method === 'GET';
  const aliceSays = {
    items: [
      {
        id: 'm1',
        role: 'User',
        content: 'A SECRET QUESTION',
        citations: null,
        intent: null,
        model: null,
        templateVersion: null,
        tokensIn: null,
        tokensOut: null,
        fallbackUsed: false,
        createdAt: '2026-11-17T10:00:00Z',
      },
    ],
    page: 1,
    pageSize: 200,
    totalCount: 1,
  };

  function setupChat() {
    const stream = new RecordingStream();
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([errorInterceptor])),
        provideHttpClientTesting(),
        provideRouter(routes, withComponentInputBinding()),
        { provide: CURRENT_ROLE, useFactory: () => inject(AuthSession).role },
        { provide: ChatStream, useValue: stream },
      ],
    });
    vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    return { stream, http: TestBed.inject(HttpTestingController) };
  }

  afterEach(() => {
    harness = null;
    TestBed.resetTestingModule();
  });

  it("a user who signs in after another one on the same tab does not see the first one's conversation, and the server is asked", async () => {
    const { http } = setupChat();
    signIn('Viewer');
    const page = await RouterTestingHarness.create();
    await page.navigateByUrl(`/chat/${CHAT}`);
    await page.fixture.whenStable();
    http.expectOne(messagesUrl).flush(aliceSays);
    http
      .match((r) => r.url === '/api/chats')
      .forEach((r) => r.flush({ items: [], page: 1, pageSize: 50, totalCount: 0 }));
    await page.fixture.whenStable();
    expect((page.fixture.nativeElement as HTMLElement).textContent).toContain('A SECRET QUESTION');

    // Alice's session ends (a revoked refresh token, an expiry, an Admin changing her role) ...
    TestBed.inject(AuthSession).expire();
    await page.fixture.whenStable();
    expect(TestBed.inject(Router).url).toContain('/login');
    // ... and Bob signs in on the same tab and follows the returnUrl.
    signIn('Viewer');
    await page.navigateByUrl(`/chat/${CHAT}`);
    await page.fixture.whenStable();

    // A fresh store has to ask the server, which says that chat is not Bob's.
    http
      .expectOne(messagesUrl)
      .flush({ detail: 'That chat was not found.' }, { status: 404, statusText: 'Not Found' });
    http
      .match((r) => r.url === '/api/chats')
      .forEach((r) => r.flush({ items: [], page: 1, pageSize: 50, totalCount: 0 }));
    await page.fixture.whenStable();

    const shown = (page.fixture.nativeElement as HTMLElement).textContent ?? '';
    expect(shown).not.toContain('A SECRET QUESTION');
    expect(shown).toContain('That chat was not found.');
  });

  it('leaving the chat area aborts an answer that is still streaming', async () => {
    const { stream, http } = setupChat();
    signIn('Viewer');
    const page = await RouterTestingHarness.create();
    await page.navigateByUrl(`/chat/${CHAT}`);
    await page.fixture.whenStable();
    const chat = chatPageOf(page);
    http.expectOne(messagesUrl).flush({ items: [], page: 1, pageSize: 200, totalCount: 0 });
    http
      .match((r) => r.url === '/api/chats')
      .forEach((r) => r.flush({ items: [], page: 1, pageSize: 50, totalCount: 0 }));
    await page.fixture.whenStable();
    storeOf(chat).send('a question', () => undefined);
    expect(stream.asked).toBe(1);
    expect(stream.unsubscribed).toBe(0);

    await page.navigateByUrl('/folders');
    http.match(() => true).forEach((r) => r.flush([]));

    expect(stream.unsubscribed).toBe(1);
  });

  it('does NOT lose the answer when a new chat gets its address (the page is re-created, the store is not)', async () => {
    const { stream, http } = setupChat();
    signIn('Viewer');
    const page = await RouterTestingHarness.create();
    await page.navigateByUrl('/chat');
    await page.fixture.whenStable();
    const first = chatPageOf(page);
    http
      .match(() => true)
      .forEach((r) => r.flush({ items: [], page: 1, pageSize: 50, totalCount: 0 }));
    const store = storeOf(first);

    store.send('first question', () => undefined);
    http
      .expectOne((r) => r.method === 'POST' && r.url === '/api/chats')
      .flush(
        {
          id: CHAT,
          title: 'New chat',
          createdAt: '2026-11-17T10:00:00Z',
          updatedAt: '2026-11-17T10:00:00Z',
        },
        { status: 201, statusText: 'Created' },
      );
    expect(stream.asked).toBe(1);

    await page.navigateByUrl(`/chat/${CHAT}`); // what the page does once the chat exists
    await page.fixture.whenStable();
    const second = chatPageOf(page);
    http
      .match(() => true)
      .forEach((r) => r.flush({ items: [], page: 1, pageSize: 50, totalCount: 0 }));

    expect(second).not.toBe(first); // the page was created again ...
    expect(storeOf(second)).toBe(store); // ... with the same store
    expect(stream.unsubscribed).toBe(0);
  });
});
