import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { MatDialog } from '@angular/material/dialog';
import { Router, provideRouter } from '@angular/router';
import { provideMarkdown } from 'ngx-markdown';
import { AnswerRenderer } from '../../../shared/markdown/answer-renderer';
import { Observable, Subject } from 'rxjs';
import { ApiError } from '../../../core/http/api-error';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import type { ChatMessageItem, ChatSummary } from '../../../shared/api/models';
import { ChatEvent } from '../data-access/chat-events';
import { ChatStream } from '../data-access/chat-stream.service';
import { ChatLayout } from '../data-access/chat-layout';
import { ChatStore } from '../data-access/chat.store';
import { ChatPage } from './chat.page';

const CHAT = '3f2c9a1e-5b7d-4c1a-9d0e-2a6b8c4d7e10';
const HOSTILE = '<img src=x onerror="window.__pwned=true">';
const summary = (id: string, title: string): ChatSummary => ({
  id,
  title,
  createdAt: '2026-11-17T10:00:00Z',
  updatedAt: '2026-11-17T10:00:00Z',
});
const stored = (
  id: string,
  role: 'User' | 'Assistant',
  content: string,
  extra: Partial<ChatMessageItem> = {},
): ChatMessageItem => ({
  id,
  role,
  content,
  citations: null,
  intent: null,
  model: null,
  templateVersion: null,
  tokensIn: null,
  tokensOut: null,
  fallbackUsed: false,
  createdAt: '2026-11-17T10:00:00Z',
  ...extra,
});
const paged = <T>(items: T[]) => ({ items, page: 1, pageSize: 50, totalCount: items.length });
const isChats = (r: { url: string; method: string }) =>
  r.url === '/api/chats' && r.method === 'GET';
const isMessages = (r: { url: string; method: string }) =>
  r.url === `/api/chats/${CHAT}/messages` && r.method === 'GET';

class FakeStream {
  events = new Subject<ChatEvent>();
  readonly asked: string[] = [];
  unsubscribed = 0;
  send(_chatId: string, content: string): Observable<ChatEvent> {
    this.asked.push(content);
    this.events = new Subject<ChatEvent>();
    const events = this.events;
    return new Observable<ChatEvent>((subscriber) => {
      const inner = events.subscribe(subscriber);
      return () => {
        this.unsubscribed++;
        inner.unsubscribe();
      };
    });
  }
}

let controller: HttpTestingController | null = null;

async function render(chatId: string | null = null, chats: ChatSummary[] = []) {
  const stream = new FakeStream();
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      provideRouter([]),
      provideMarkdown(),
      AnswerRenderer,
      ChatStore,
      ChatLayout,
      { provide: ChatStream, useValue: stream },
    ],
  });
  vi.spyOn(console, 'warn').mockImplementation(() => undefined);
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
  controller = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(ChatPage);
  if (chatId !== null) {
    fixture.componentRef.setInput('id', chatId);
  }

  fixture.detectChanges();
  controller.expectOne(isChats).flush(paged(chats));
  if (chatId !== null) {
    return {
      fixture,
      stream,
      navigate,
      http: controller,
      root: fixture.nativeElement as HTMLElement,
      opened: controller.expectOne(isMessages),
    };
  }

  await fixture.whenStable();
  return {
    fixture,
    stream,
    navigate,
    http: controller,
    root: fixture.nativeElement as HTMLElement,
    opened: null,
  };
}

/** A controllable `matchMedia` for the one breakpoint the page asks about: `narrow` is what it answers, `set` is a window being resized. */
function stubViewport(narrow: boolean) {
  const listeners = new Set<(event: { matches: boolean }) => void>();
  const query = {
    matches: narrow,
    addEventListener: (_: string, listener: (event: { matches: boolean }) => void) =>
      listeners.add(listener),
    removeEventListener: (_: string, listener: (event: { matches: boolean }) => void) =>
      listeners.delete(listener),
  };
  vi.stubGlobal('matchMedia', () => query);
  return {
    listeners,
    set(next: boolean) {
      query.matches = next;
      listeners.forEach((listener) => listener({ matches: next }));
    },
  };
}

const sidebar = (root: HTMLElement) => root.querySelector('aside.side') as HTMLElement;
const isOpen = (root: HTMLElement) => root.querySelector('.console')?.classList.contains('open');
const toggle = (root: HTMLElement) =>
  root.querySelector('button[aria-label="Show or hide your chats"]') as HTMLButtonElement;

async function ask(
  fixture: { whenStable(): Promise<unknown> },
  root: HTMLElement,
  question: string,
) {
  const box = root.querySelector('textarea') as HTMLTextAreaElement;
  box.value = question;
  box.dispatchEvent(new Event('input'));
  await fixture.whenStable();
  (root.querySelector('button[type=submit]') as HTMLButtonElement).click();
  await fixture.whenStable();
}

describe('ChatPage', () => {
  afterEach(() => {
    try {
      controller?.verify();
    } finally {
      controller = null;
      TestBed.inject(MatDialog).closeAll();
      TestBed.resetTestingModule();
      vi.unstubAllGlobals();
      delete (window as unknown as Record<string, unknown>)['__pwned'];
    }
  });

  it('starts as an empty chat that says what to do', async () => {
    const { root } = await render();

    expect(root.querySelector('.welcome h2')?.textContent).toBe('Ask about your documents');
    expect(root.querySelectorAll('.welcome .tip')).toHaveLength(3);
    expect(root.querySelector('textarea')).not.toBeNull();
  });

  it('titles a new chat "New chat" and an open one by its own title', async () => {
    const fresh = await render();
    expect(fresh.root.querySelector('h1.title')?.textContent).toBe('New chat');
    TestBed.resetTestingModule();

    const { root, opened, fixture } = await render(CHAT, [summary(CHAT, 'Leave policy')]);
    opened?.flush(paged([]));
    await fixture.whenStable();
    expect(root.querySelector('h1.title')?.textContent).toBe('Leave policy');
  });

  it('does not call an open conversation "New chat" when its title is not in the list (an older chat, or the list has not arrived)', async () => {
    const { root, opened, fixture } = await render(CHAT, []); // the list came back without it
    opened?.flush(
      paged([stored('m1', 'User', 'What is the travel allowance for a night out of town?')]),
    );
    await fixture.whenStable();

    expect(root.querySelector('h1.title')?.textContent).toBe(
      'What is the travel allowance for a night out of town?',
    );
  });

  it('says "Conversation" for an open chat that is neither in the list nor has a question yet, and cuts a long first question short', async () => {
    const empty = await render(CHAT, []);
    empty.opened?.flush(paged([]));
    await empty.fixture.whenStable();
    expect(empty.root.querySelector('h1.title')?.textContent).toBe('Conversation');
    TestBed.resetTestingModule();

    const { root, opened, fixture } = await render(CHAT, []);
    opened?.flush(paged([stored('m1', 'User', 'x'.repeat(200))]));
    await fixture.whenStable();
    expect(root.querySelector('h1.title')?.textContent).toBe('x'.repeat(60));
  });

  it('shows an Answering… status in the header only while an answer is arriving', async () => {
    const { fixture, root, stream, http } = await render();
    expect(root.querySelector('.status')).toBeNull();

    await ask(fixture, root, 'q');
    http
      .expectOne((r) => r.method === 'POST')
      .flush(summary(CHAT, 'New chat'), { status: 201, statusText: 'Created' });
    stream.events.next({ type: 'token', text: 'Part' });
    await fixture.whenStable();
    expect(root.querySelector('.status')?.textContent).toContain('Answering…');

    stream.events.next({
      type: 'done',
      tokensIn: 1,
      tokensOut: 1,
      fallbackUsed: false,
      guardrailFlags: [],
      messageId: 'm2',
    });
    http.expectOne(isChats).flush(paged([summary(CHAT, 'q')]));
    await fixture.whenStable();
    expect(root.querySelector('.status')).toBeNull();
  });

  describe('the list of chats', () => {
    it('is open beside the conversation on a wide screen, and the button hides and shows it (a hidden list is also out of the tab order)', async () => {
      stubViewport(false);
      const { fixture, root } = await render();

      expect(isOpen(root)).toBe(true);
      expect(toggle(root).getAttribute('aria-expanded')).toBe('true');
      expect(sidebar(root).hasAttribute('inert')).toBe(false);

      toggle(root).click();
      await fixture.whenStable();
      expect(isOpen(root)).toBe(false);
      expect(toggle(root).getAttribute('aria-expanded')).toBe('false');
      expect(sidebar(root).hasAttribute('inert')).toBe(true);

      toggle(root).click();
      await fixture.whenStable();
      expect(isOpen(root)).toBe(true);
    });

    it('is a closed drawer on a narrow screen, and closes again after a chat is chosen, on Escape and on a tap outside it', async () => {
      stubViewport(true);
      const { fixture, root } = await render(null, [summary(CHAT, 'Leave policy')]);
      expect(isOpen(root)).toBe(false);
      expect(sidebar(root).hasAttribute('inert')).toBe(true);

      toggle(root).click();
      await fixture.whenStable();
      expect(isOpen(root)).toBe(true);
      (root.querySelector('app-chat-list a.title') as HTMLAnchorElement).click();
      await fixture.whenStable();
      expect(isOpen(root)).toBe(false);

      toggle(root).click();
      await fixture.whenStable();
      root
        .querySelector('.console')
        ?.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      await fixture.whenStable();
      expect(isOpen(root)).toBe(false);

      toggle(root).click();
      await fixture.whenStable();
      (root.querySelector('button.scrim') as HTMLButtonElement).click();
      await fixture.whenStable();
      expect(isOpen(root)).toBe(false);
    });

    it('stays open on Escape or after a chat is chosen when the screen is wide (it is a column there, not a drawer)', async () => {
      stubViewport(false);
      const { fixture, root } = await render(null, [summary(CHAT, 'Leave policy')]);

      root
        .querySelector('.console')
        ?.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      (root.querySelector('app-chat-list a.title') as HTMLAnchorElement).click();
      await fixture.whenStable();

      expect(isOpen(root)).toBe(true);
    });

    it('takes the keyboard into a drawer when it opens, and gives it back to the button when it closes (Escape, a chat, the Close button, a tap outside)', async () => {
      stubViewport(true);
      const { fixture, root } = await render(null, [summary(CHAT, 'Leave policy')]);
      const first = () => root.querySelector('#chat-sidebar a') as HTMLElement;
      const reopen = async () => {
        toggle(root).click();
        await fixture.whenStable();
        expect(document.activeElement).toBe(first());
      };
      const escape = () =>
        document.activeElement?.dispatchEvent(
          new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }),
        );

      await reopen();
      escape();
      await fixture.whenStable();
      expect(isOpen(root)).toBe(false);
      expect(document.activeElement).toBe(toggle(root));

      await reopen();
      (root.querySelector('app-chat-list a.title') as HTMLAnchorElement).click(); // a chat is chosen
      await fixture.whenStable();
      expect(document.activeElement).toBe(toggle(root));

      await reopen();
      (root.querySelector('button.close') as HTMLButtonElement).click();
      await fixture.whenStable();
      expect(isOpen(root)).toBe(false);
      expect(document.activeElement).toBe(toggle(root));

      await reopen();
      (root.querySelector('button.scrim') as HTMLButtonElement).click();
      await fixture.whenStable();
      expect(document.activeElement).toBe(toggle(root));
    });

    it('hands the keyboard to the toggle button of the page that replaces this one (choosing a chat can make the page anew, and the old page is gone before it can)', async () => {
      stubViewport(true);
      const first = await render();
      TestBed.inject(ChatLayout).requestToggleFocus(); // what the old page did as its drawer closed
      first.fixture.destroy(); // and was destroyed

      const again = TestBed.createComponent(ChatPage);
      again.detectChanges();
      controller?.expectOne(isChats).flush(paged([]));
      await again.whenStable();

      expect(document.activeElement).toBe(toggle(again.nativeElement as HTMLElement));
      expect(TestBed.inject(ChatLayout).takeToggleFocus()).toBe(false); // taken, not left for the next page
    });

    it('does not move the keyboard when a page is made and nothing asked for it', async () => {
      stubViewport(true);
      const { root } = await render();

      expect(document.activeElement).not.toBe(toggle(root));
    });

    it('has a Close button inside the drawer for a keyboard or a screen reader, and keeps the tap-away backdrop out of both', async () => {
      stubViewport(true);
      const { root } = await render();

      expect(root.querySelector('button.close')?.getAttribute('aria-label')).toBe(
        'Close the list of chats',
      );
      const scrim = root.querySelector('button.scrim') as HTMLElement;
      expect(scrim.getAttribute('aria-hidden')).toBe('true');
      expect(scrim.getAttribute('tabindex')).toBe('-1');
    });

    it('makes the page behind an open drawer inert (so Tab cannot reach the question box under the backdrop), and only then', async () => {
      stubViewport(true);
      const { fixture, root } = await render();
      const main = root.querySelector('section.main') as HTMLElement;
      expect(main.hasAttribute('inert')).toBe(false);

      toggle(root).click();
      await fixture.whenStable();
      expect(main.hasAttribute('inert')).toBe(true);

      (root.querySelector('button.close') as HTMLButtonElement).click();
      await fixture.whenStable();
      expect(main.hasAttribute('inert')).toBe(false);
    });

    it('does not make the page inert, or move the keyboard, when the list is a column on a wide screen', async () => {
      stubViewport(false);
      const { fixture, root } = await render();
      const main = root.querySelector('section.main') as HTMLElement;
      const box = root.querySelector('textarea') as HTMLTextAreaElement;
      box.focus();

      toggle(root).click(); // hide the column
      await fixture.whenStable();
      toggle(root).click(); // and show it again
      await fixture.whenStable();

      expect(main.hasAttribute('inert')).toBe(false);
      expect(document.activeElement).not.toBe(root.querySelector('#chat-sidebar a'));
    });

    it('keeps a list the person hid hidden when the page is created again (a new chat gets its address: the page is made anew)', async () => {
      stubViewport(false);
      const first = await render();
      toggle(first.root).click();
      await first.fixture.whenStable();
      expect(isOpen(first.root)).toBe(false);

      const again = TestBed.createComponent(ChatPage); // same chat area, so the same ChatLayout
      again.detectChanges();
      controller?.expectOne(isChats).flush(paged([]));
      await again.whenStable();

      expect(isOpen(again.nativeElement as HTMLElement)).toBe(false);
    });

    it('follows the window across the breakpoint: out of the way when it becomes narrow, back beside the conversation when it becomes wide', async () => {
      const viewport = stubViewport(false);
      const { fixture, root } = await render();
      expect(isOpen(root)).toBe(true);

      viewport.set(true); // a window made smaller, or a phone turned upright
      await fixture.whenStable();
      expect(isOpen(root)).toBe(false);

      viewport.set(false);
      await fixture.whenStable();
      expect(isOpen(root)).toBe(true);
    });
  });

  it('shows the conversation of the chat in the address, and the list with it highlighted', async () => {
    const { fixture, root, opened } = await render(CHAT, [summary(CHAT, 'Leave policy')]);
    opened?.flush(
      paged([
        stored('m1', 'User', 'What is the leave policy?'),
        stored('m2', 'Assistant', 'You get **24 days** [1].', {
          citations: [{ n: 1, documentId: 'd', fileName: 'Leave.pdf', page: 3 }],
        }),
      ]),
    );
    await fixture.whenStable();

    await vi.waitFor(() =>
      expect(root.querySelector('.assistant strong')?.textContent).toBe('24 days'),
    );
    expect(root.querySelector('.user')?.textContent).toContain('What is the leave policy?');
    expect(root.querySelector('.assistant')?.textContent).not.toContain('[1]');
    expect(root.querySelector('.sources li')?.textContent?.replace(/\s+/g, ' ').trim()).toBe(
      '1 Leave.pdf, page 3',
    );
    expect(root.querySelector('app-chat-list a.title')?.getAttribute('aria-current')).toBe('page');
  });

  it('asks a question in a new chat: creates the chat, puts its id in the address, streams the answer, and shows the citation', async () => {
    const { fixture, root, stream, http, navigate } = await render();

    await ask(fixture, root, 'What is the leave policy?');
    http
      .expectOne((r) => r.method === 'POST' && r.url === '/api/chats')
      .flush(summary(CHAT, 'New chat'), { status: 201, statusText: 'Created' });
    await fixture.whenStable();

    expect(navigate).toHaveBeenCalledWith(['/chat', CHAT], { replaceUrl: true });
    expect(stream.asked).toEqual(['What is the leave policy?']);
    expect((root.querySelector('textarea') as HTMLTextAreaElement).value).toBe('');
    expect(root.querySelector('.user')?.textContent).toContain('What is the leave policy?');

    stream.events.next({ type: 'token', text: 'You get **24 days** ' });
    stream.events.next({ type: 'token', text: 'of leave [1].' });
    await fixture.whenStable();
    await vi.waitFor(() =>
      expect(root.querySelector('.assistant strong')?.textContent).toBe('24 days'),
    );
    expect(root.querySelector('.assistant')?.textContent).not.toContain('[1]'); // hidden while it arrives
    expect(root.querySelector('.sources')).toBeNull(); // the sources come at the end
    expect(root.querySelector('button[aria-label="Stop generating the answer"]')).not.toBeNull();

    stream.events.next({
      type: 'citations',
      citations: [{ n: 1, documentId: 'd', fileName: 'Leave policy.pdf', page: 3 }],
    });
    stream.events.next({
      type: 'done',
      tokensIn: 5,
      tokensOut: 5,
      fallbackUsed: false,
      guardrailFlags: [],
      messageId: 'm2',
    });
    http.expectOne(isChats).flush(paged([summary(CHAT, 'What is the leave policy?')]));
    await fixture.whenStable();

    await vi.waitFor(() => expect(root.querySelector('.sources li')).not.toBeNull());
    expect(root.querySelector('.sources li')?.textContent?.replace(/\s+/g, ' ').trim()).toBe(
      '1 Leave policy.pdf, page 3',
    );
    expect(root.querySelector('.assistant')?.textContent).not.toContain('[1]');
    expect(root.querySelector('button[type=submit]')).not.toBeNull(); // Send is back
  });

  it('stops the answer with the Stop button and says the partial answer was not saved', async () => {
    const { fixture, root, stream, http } = await render();
    await ask(fixture, root, 'q');
    http
      .expectOne((r) => r.method === 'POST')
      .flush(summary(CHAT, 'New chat'), { status: 201, statusText: 'Created' });
    stream.events.next({ type: 'token', text: 'Part of an' });
    await fixture.whenStable();

    (
      root.querySelector('button[aria-label="Stop generating the answer"]') as HTMLButtonElement
    ).click();
    await fixture.whenStable();

    expect(stream.unsubscribed).toBe(1);
    expect(root.textContent).toContain('Stopped. This partial answer was not saved.');
    expect(root.querySelector('[role=alert]')).toBeNull();
    expect(root.querySelector('button[type=submit]')).not.toBeNull();
  });

  it('discards a streamed answer that the server then rejects, and shows what was actually saved (A12)', async () => {
    const { fixture, root, stream, http, opened } = await render(CHAT);
    opened?.flush(paged([]));
    await fixture.whenStable();
    await ask(fixture, root, 'Tell me about the HR folder');
    stream.events.next({ type: 'token', text: 'The HR folder contains SECRET salaries' });
    await fixture.whenStable();
    await vi.waitFor(() =>
      expect(root.querySelector('.assistant')?.textContent).toContain('SECRET'),
    );

    stream.events.next({ type: 'error', code: 'permission_leak_blocked', message: 'x' });
    http
      .expectOne(isMessages)
      .flush(
        paged([
          stored('u', 'User', 'Tell me about the HR folder'),
          stored('a', 'Assistant', 'I could not find that in your documents.'),
        ]),
      );
    await fixture.whenStable();

    // The saved answer is painted on the next animation frame.
    await vi.waitFor(() =>
      expect(root.textContent).toContain('I could not find that in your documents.'),
    );
    expect(root.textContent).not.toContain('SECRET');
    expect(root.querySelector('[role=alert]')?.textContent).toContain('held back');
  });

  it('puts the question back in the box when the server refuses it (too many questions)', async () => {
    const { fixture, root, stream, opened } = await render(CHAT);
    opened?.flush(paged([]));
    await fixture.whenStable();

    await ask(fixture, root, 'My important question');
    stream.events.error(new ApiError(429, null, 'slow down', null, null, 7));
    await fixture.whenStable();
    await fixture.whenStable();

    expect(root.querySelector('[role=alert]')?.textContent).toContain('try again in 7 seconds');
    expect((root.querySelector('textarea') as HTMLTextAreaElement).value).toBe(
      'My important question',
    );
  });

  it('renders a hostile stored answer safely, with a hostile source name as text (A9, A11)', async () => {
    const { fixture, root, opened } = await render(CHAT);
    opened?.flush(
      paged([
        stored('u', 'User', HOSTILE),
        stored(
          'a',
          'Assistant',
          `${HOSTILE}\n\n[x](javascript:window.__pwned=true) <script>window.__pwned=true</script> see [1]`,
          {
            citations: [{ n: 1, documentId: 'd', fileName: `${HOSTILE}.pdf`, page: 1 }],
          },
        ),
      ]),
    );
    await fixture.whenStable();

    await vi.waitFor(() => expect(root.querySelector('.sources li')).not.toBeNull());
    expect(root.querySelector('img, script, a[href^=javascript]')).toBeNull();
    expect(root.querySelector('.sources li')?.textContent).toContain(`${HOSTILE}.pdf`);
    expect((window as unknown as Record<string, unknown>)['__pwned']).toBeUndefined();
  });

  it('asks before deleting a chat, naming it as text, then deletes it and goes to a new chat', async () => {
    const { fixture, root, http, navigate, opened } = await render(CHAT, [summary(CHAT, HOSTILE)]);
    opened?.flush(paged([]));
    await fixture.whenStable();

    (root.querySelector('app-chat-list li button') as HTMLButtonElement).click();
    await fixture.whenStable();
    const content = document.querySelector('mat-dialog-content') as HTMLElement;
    expect(content.textContent).toContain(HOSTILE);
    expect(content.querySelector('img')).toBeNull();
    http.expectNone((r) => r.method === 'DELETE');

    (document.querySelectorAll('mat-dialog-actions button')[1] as HTMLButtonElement).click();
    const request = await vi.waitFor(() =>
      http.expectOne((r) => r.method === 'DELETE' && r.url === `/api/chats/${CHAT}`),
    );
    request.flush(null, { status: 204, statusText: 'No Content' });
    await fixture.whenStable();

    expect(navigate).toHaveBeenCalledWith(['/chat']);
    expect(root.querySelector('app-chat-list li')).toBeNull();
  });

  it('shows the server message when a conversation cannot be opened', async () => {
    const { fixture, root, opened } = await render(CHAT);
    opened?.flush({ detail: 'That chat was not found.' }, { status: 404, statusText: 'Not Found' });
    await fixture.whenStable();

    expect(root.querySelector('[role=alert]')?.textContent).toContain('That chat was not found.');
    expect(root.querySelector('.welcome')).toBeNull();
  });
});
