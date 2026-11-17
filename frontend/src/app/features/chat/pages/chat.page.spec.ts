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
      { provide: ChatStream, useValue: stream },
    ],
  });
  vi.spyOn(console, 'warn').mockImplementation(() => undefined);
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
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
      delete (window as unknown as Record<string, unknown>)['__pwned'];
    }
  });

  it('starts as an empty chat that says what to do', async () => {
    const { root } = await render();

    expect(root.querySelector('app-empty-state h2')?.textContent).toBe('Ask about your documents');
    expect(root.querySelector('textarea')).not.toBeNull();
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
    expect(root.querySelectorAll('button.cite')).toHaveLength(1);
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
    expect(root.querySelector('button.cite')).toBeNull(); // the sources come at the end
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

    await vi.waitFor(() => expect(root.querySelector('button.cite')).not.toBeNull());
    expect(root.querySelector('.sources li')?.textContent?.replace(/\s+/g, ' ').trim()).toBe(
      '[1] Leave policy.pdf, page 3',
    );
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

    await vi.waitFor(() => expect(root.querySelector('button.cite')).not.toBeNull());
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
    expect(root.querySelector('app-empty-state')).toBeNull();
  });
});
