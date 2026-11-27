import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Observable, Subject } from 'rxjs';
import { ApiError } from '../../../core/http/api-error';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import type { ChatMessageItem, ChatSummary } from '../../../shared/api/models';
import { ChatEvent } from './chat-events';
import { ChatStream } from './chat-stream.service';
import { ChatStore, MAX_QUESTION_CHARS } from './chat.store';

const CHAT = '3f2c9a1e-5b7d-4c1a-9d0e-2a6b8c4d7e10';
const OTHER = '7c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f';
const summary = (id: string, title = 'New chat'): ChatSummary => ({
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
const paged = <T>(items: T[]) => ({ items, page: 1, pageSize: 200, totalCount: items.length });
const DONE: ChatEvent = {
  type: 'done',
  tokensIn: 1,
  tokensOut: 1,
  fallbackUsed: false,
  guardrailFlags: [],
  messageId: 'm1',
};

class FakeStream {
  readonly calls: { chatId: string; content: string }[] = [];
  /** The events of the latest question: each question gets its own (a failed one cannot be reused). */
  events = new Subject<ChatEvent>();
  unsubscribed = 0;

  send(chatId: string, content: string): Observable<ChatEvent> {
    this.calls.push({ chatId, content });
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

function setup() {
  const stream = new FakeStream();
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      ChatStore,
      { provide: ChatStream, useValue: stream },
    ],
  });
  controller = TestBed.inject(HttpTestingController);
  return { store: TestBed.inject(ChatStore), http: controller, stream };
}

const isChats = (r: { url: string; method: string }) =>
  r.url === '/api/chats' && r.method === 'GET';
const isMessages = (id: string) => (r: { url: string; method: string }) =>
  r.url === `/api/chats/${id}/messages` && r.method === 'GET';

/** A store with the conversation `CHAT` open and empty. */
function openChat() {
  const world = setup();
  world.store.open(CHAT);
  world.http.expectOne(isMessages(CHAT)).flush(paged<ChatMessageItem>([]));
  return world;
}

describe('ChatStore', () => {
  // Reset even when verify() throws, so one failing test cannot leave the testing module half-configured for the next.
  afterEach(() => {
    try {
      controller?.verify();
    } finally {
      controller = null;
      TestBed.resetTestingModule();
    }
  });

  describe('the chat list', () => {
    it('loads my chats', () => {
      const { store, http } = setup();

      store.loadChats();
      const request = http.expectOne(isChats);
      expect(request.request.params.get('pageSize')).toBe('50');
      request.flush(paged([summary('a', 'Leave policy'), summary('b')]));

      expect(store.chats().map((c) => c.title)).toEqual(['Leave policy', 'New chat']);
      expect(store.chatsLoading()).toBe(false);
    });

    it('shows the server message when the list cannot be loaded', () => {
      const { store, http } = setup();

      store.loadChats();
      http
        .expectOne(isChats)
        .flush({ detail: 'Unavailable.' }, { status: 503, statusText: 'Unavailable' });

      expect(store.chatsError()).toBe('Unavailable.');
    });

    it('deletes a chat and, when it is the open one, empties the screen', () => {
      const { store, http } = setup();
      store.loadChats();
      http.expectOne(isChats).flush(paged([summary(CHAT), summary(OTHER)]));
      store.open(CHAT);
      http.expectOne(isMessages(CHAT)).flush(paged([stored('m', 'User', 'hi')]));

      store.deleteChat(CHAT);
      http
        .expectOne((r) => r.method === 'DELETE' && r.url === `/api/chats/${CHAT}`)
        .flush(null, { status: 204, statusText: 'No Content' });

      expect(store.chats().map((c) => c.id)).toEqual([OTHER]);
      expect(store.chatId()).toBeNull();
      expect(store.messages()).toEqual([]);
    });
  });

  describe('opening a conversation', () => {
    it('shows the stored messages: roles, text and citations (none stored means none shown)', () => {
      const { store, http } = setup();

      store.open(CHAT);
      expect(store.messagesLoading()).toBe(true);
      http.expectOne(isMessages(CHAT)).flush(
        paged([
          stored('m1', 'User', 'What is the leave policy?'),
          stored('m2', 'Assistant', '24 days [1]', {
            citations: [{ n: 1, documentId: 'd', fileName: 'Leave.pdf', page: 3 }],
          }),
          stored('m3', 'Assistant', 'No citations here'),
        ]),
      );

      expect(store.messages().map((m) => [m.role, m.text, m.citations.length, m.state])).toEqual([
        ['user', 'What is the leave policy?', 0, 'complete'],
        ['assistant', '24 days [1]', 1, 'complete'],
        ['assistant', 'No citations here', 0, 'complete'],
      ]);
      expect(store.messagesLoading()).toBe(false);
    });

    it("shows the server message when a conversation cannot be opened (404 for somebody else's chat)", () => {
      const { store, http } = setup();

      store.open(CHAT);
      http
        .expectOne(isMessages(CHAT))
        .flush({ detail: 'Chat not found.' }, { status: 404, statusText: 'Not Found' });

      expect(store.messagesError()).toBe('Chat not found.');
    });

    it('does nothing when the conversation is already the open one', () => {
      const { store, http } = openChat();

      store.open(CHAT);

      http.expectNone(isMessages(CHAT));
      expect(store.messagesLoading()).toBe(false);
    });

    it('ignores a late answer for a conversation that is no longer open', () => {
      const { store, http } = setup();
      store.open(CHAT);
      const late = http.expectOne(isMessages(CHAT));

      store.open(OTHER);
      late.flush(paged([stored('x', 'User', 'old chat')]));
      http.expectOne(isMessages(OTHER)).flush(paged([stored('y', 'User', 'new chat')]));

      expect(store.messages().map((m) => m.text)).toEqual(['new chat']);
    });

    it('stops a running answer when the user opens another conversation', () => {
      const { store, http, stream } = openChat();
      store.send('question', () => undefined);
      expect(stream.calls).toHaveLength(1);

      store.open(OTHER);
      http.expectOne(isMessages(OTHER)).flush(paged([]));

      expect(stream.unsubscribed).toBe(1);
      expect(store.status()).toBe('idle');
    });
  });

  describe('asking', () => {
    it('streams the answer into a message that grows token by token, then settles with its citations', () => {
      const { store, http, stream } = openChat();

      store.send('  What is the leave policy?  ', () => undefined);
      expect(stream.calls).toEqual([{ chatId: CHAT, content: 'What is the leave policy?' }]);
      expect(store.status()).toBe('sending');
      expect(store.messages().map((m) => [m.role, m.text, m.state])).toEqual([
        ['user', 'What is the leave policy?', 'complete'],
        ['assistant', '', 'streaming'],
      ]);

      stream.events.next({
        type: 'meta',
        intent: 'document_question',
        model: 'm',
        templateVersion: 'qa.v1',
      });
      stream.events.next({ type: 'token', text: 'You get ' });
      expect(store.status()).toBe('streaming');
      stream.events.next({ type: 'token', text: '24 days [1].' });
      expect(store.messages()[1].text).toBe('You get 24 days [1].');
      expect(store.messages()[1].citations).toEqual([]); // no sources are known until the server sends them

      const citations = [{ n: 1, documentId: 'd', fileName: 'Leave.pdf', page: 3 }];
      stream.events.next({ type: 'citations', citations });
      stream.events.next(DONE);

      expect(store.messages()[1]).toMatchObject({
        text: 'You get 24 days [1].',
        citations,
        state: 'complete',
      });
      expect(store.status()).toBe('idle');
      expect(store.busy()).toBe(false);
      expect(stream.unsubscribed).toBe(1);
      http.expectOne(isChats).flush(paged([summary(CHAT, 'What is the leave policy?')])); // the title the first question gave
    });

    it('creates a chat first when none is open, tells the page its id, and reloads the list when the answer is done', () => {
      const { store, http, stream } = setup();
      const created = vi.fn();

      store.send('First question', created);
      const create = http.expectOne((r) => r.method === 'POST' && r.url === '/api/chats');
      expect(create.request.body).toEqual({ title: null });
      create.flush(summary(CHAT), { status: 201, statusText: 'Created' });

      expect(created).toHaveBeenCalledWith(CHAT);
      expect(store.chatId()).toBe(CHAT);
      expect(store.chats().map((c) => c.id)).toEqual([CHAT]);
      expect(stream.calls).toEqual([{ chatId: CHAT, content: 'First question' }]);

      stream.events.next({ type: 'token', text: 'Answer' });
      stream.events.next(DONE);
      http.expectOne(isChats).flush(paged([summary(CHAT, 'First question')]));

      expect(store.chats()[0].title).toBe('First question');
      http.expectNone(isMessages(CHAT)); // the conversation on screen is not re-read: it is already right
    });

    it('does not create a chat when one is already open', () => {
      const { store, http, stream } = openChat();

      store.send('Another', () => undefined);

      http.expectNone((r) => r.method === 'POST');
      expect(stream.calls).toHaveLength(1);
    });

    it.each(['', '   ', '\n\t '])('sends nothing for %j', (question) => {
      const { store, stream } = openChat();

      store.send(question, () => undefined);

      expect(stream.calls).toHaveLength(0);
      expect(store.status()).toBe('idle');
    });

    it('sends nothing while an answer is still arriving', () => {
      const { store, stream } = openChat();

      store.send('one', () => undefined);
      store.send('two', () => undefined);

      expect(stream.calls.map((c) => c.content)).toEqual(['one']);
    });

    it('refuses a question over the limit without sending it, and gives the text back', () => {
      const { store, http, stream } = openChat();
      const long = 'x'.repeat(MAX_QUESTION_CHARS + 1);

      store.send(long, () => undefined);

      expect(store.sendError()).toBe('Questions can be at most 2,000 characters.');
      expect(store.unsentQuestion()).toBe(long);
      expect(stream.calls).toHaveLength(0);
      http.expectNone((r) => r.method === 'POST');
    });

    it('accepts a question of exactly the limit', () => {
      const { store, stream } = openChat();

      store.send('x'.repeat(MAX_QUESTION_CHARS), () => undefined);

      expect(stream.calls).toHaveLength(1);
    });
  });

  describe('Stop (A8)', () => {
    it('aborts the request, keeps what has arrived marked as stopped, and shows no error', () => {
      const { store, stream } = openChat();
      store.send('q', () => undefined);
      stream.events.next({ type: 'token', text: 'Part of an ans' });

      store.stop();

      expect(stream.unsubscribed).toBe(1);
      expect(store.status()).toBe('idle');
      expect(store.sendError()).toBeNull();
      expect(store.messages()[1]).toMatchObject({ text: 'Part of an ans', state: 'stopped' });
    });

    it('ignores anything the stream says afterwards', () => {
      const { store, stream } = openChat();
      store.send('q', () => undefined);
      stream.events.next({ type: 'token', text: 'Part' });
      store.stop();

      stream.events.next({ type: 'token', text: ' MORE' });
      stream.events.next(DONE);

      expect(store.messages()[1].text).toBe('Part');
      expect(store.messages()[1].state).toBe('stopped');
    });

    it('is harmless when nothing is running', () => {
      const { store } = openChat();

      expect(() => store.stop()).not.toThrow();
      expect(store.status()).toBe('idle');
    });

    it('lets the user ask again afterwards', () => {
      const { store, stream } = openChat();
      store.send('first', () => undefined);
      store.stop();

      store.send('second', () => undefined);

      expect(stream.calls.map((c) => c.content)).toEqual(['first', 'second']);
    });

    it('ends the stream when the page goes away', () => {
      const { store, stream } = openChat();
      store.send('q', () => undefined);

      TestBed.resetTestingModule();

      expect(stream.unsubscribed).toBe(1);
    });
  });

  describe('an error after tokens (A12)', () => {
    it('removes what was streamed, says why, and reads the stored conversation again', () => {
      const { store, http, stream } = openChat();
      store.send('What is the leave policy?', () => undefined);
      stream.events.next({ type: 'token', text: 'A made-up answer that was blocked' });

      stream.events.next({ type: 'error', code: 'answer_blocked', message: 'ignored' });

      expect(store.messages().some((m) => m.text.includes('made-up'))).toBe(false);
      expect(store.sendError()).toContain('held back');
      expect(store.status()).toBe('idle');
      http
        .expectOne(isMessages(CHAT))
        .flush(
          paged([
            stored('u', 'User', 'What is the leave policy?'),
            stored('a', 'Assistant', 'I could not find that in your documents.'),
          ]),
        );
      expect(store.messages().map((m) => m.text)).toEqual([
        'What is the leave policy?',
        'I could not find that in your documents.',
      ]);
      expect(store.messages().every((m) => m.state === 'complete')).toBe(true);
    });

    it.each([
      ['llm_unavailable', 'not available right now'],
      ['llm_timeout', 'took too long'],
      ['canary_leaked', 'held back'],
      ['permission_leak_blocked', 'held back'],
      ['interrupted', 'cut off'],
      ['protocol_error', 'could not be read'],
      ['internal_error', 'Something went wrong'],
    ])('says %s in words', (code, words) => {
      const { store, http, stream } = openChat();
      store.send('q', () => undefined);

      stream.events.next({ type: 'error', code, message: 'raw' });
      http.expectOne(isMessages(CHAT)).flush(paged([]));

      expect(store.sendError()).toContain(words);
    });

    it("uses the server's own message only for a code it has no words for", () => {
      const { store, http, stream } = openChat();
      store.send('q', () => undefined);

      stream.events.next({
        type: 'error',
        code: 'something_new',
        message: 'A new kind of problem.',
      });
      http.expectOne(isMessages(CHAT)).flush(paged([]));

      expect(store.sendError()).toBe('A new kind of problem.');
    });

    it('does not give the question back: the server saved it', () => {
      const { store, http, stream } = openChat();
      store.send('q', () => undefined);

      stream.events.next({ type: 'error', code: 'llm_unavailable', message: '' });
      http.expectOne(isMessages(CHAT)).flush(paged([]));

      expect(store.unsentQuestion()).toBeNull();
    });
  });

  describe('a request that fails before the answer starts', () => {
    it('shows how long to wait when rate limited, removes the empty answer and gives the question back', () => {
      const { store, stream } = openChat();
      store.send('my question', () => undefined);

      // The stream's own error channel: an ApiError from the request, before any event.
      (stream.events as Subject<ChatEvent>).error(
        new ApiError(429, 'Chat.RateLimited', 'slow', null, null, 12),
      );

      expect(store.sendError()).toBe('You are asking too quickly. Please try again in 12 seconds.');
      expect(store.unsentQuestion()).toBe('my question');
      expect(store.messages().some((m) => m.state === 'streaming')).toBe(false);
      expect(store.status()).toBe('idle');
    });

    it.each([
      [404, 'That chat was not found.'],
      [502, 'The service is not available right now. Please try again shortly.'],
      [0, 'The server could not be reached. Check your connection and try again.'],
    ])('shows the words for a %i', (status, words) => {
      const { store, stream } = openChat();
      store.send('q', () => undefined);

      (stream.events as Subject<ChatEvent>).error(
        new ApiError(status, null, words, null, null, null),
      );

      expect(store.sendError()).toBe(words);
      expect(store.unsentQuestion()).toBe('q');
    });

    it('gives the question back when the chat cannot be created', () => {
      const { store, http, stream } = setup();

      store.send('hello', () => undefined);
      http
        .expectOne((r) => r.method === 'POST')
        .flush({ detail: 'Could not create.' }, { status: 500, statusText: 'Error' });

      expect(store.sendError()).toBe('Could not create.');
      expect(store.unsentQuestion()).toBe('hello');
      expect(store.status()).toBe('idle');
      expect(stream.calls).toHaveLength(0);
    });

    it('clears the old error and the unsent question on the next successful send', () => {
      const { store, stream } = openChat();
      store.send('one', () => undefined);
      (stream.events as Subject<ChatEvent>).error(
        new ApiError(502, null, 'down', null, null, null),
      );
      expect(store.sendError()).not.toBeNull();

      store.send('two', () => undefined);

      expect(store.sendError()).toBeNull();
      expect(store.unsentQuestion()).toBeNull();
    });
  });

  describe('tool status (M6 A1)', () => {
    const tool = (name: string, status: string): ChatEvent => ({ type: 'tool', name, status });
    const status = (store: ChatStore) => store.messages()[1].toolStatus;

    it('shows a fixed label for a tool that is running, before the meta event and before any token', () => {
      const { store, stream } = openChat();
      store.send('Which folders can I upload to?', () => undefined);
      expect(status(store)).toBeNull();

      stream.events.next(tool('list_my_folders', 'running'));

      expect(status(store)).toEqual({ label: 'Checking your folders', outcome: 'running' });
      expect(store.messages()[1].text).toBe('');
      expect(store.messages()[1].state).toBe('streaming');
      expect(store.status()).toBe('sending'); // still waiting for the answer itself
    });

    it('follows the status of a call and then of the next call', () => {
      const { store, stream } = openChat();
      store.send('q', () => undefined);

      stream.events.next(tool('search_files', 'running'));
      expect(status(store)?.label).toBe('Searching your files');
      stream.events.next(tool('search_files', 'ok'));
      expect(status(store)).toEqual({ label: 'Searched your files', outcome: 'done' });
      stream.events.next(tool('get_document_info', 'running'));
      expect(status(store)?.label).toBe('Reading document details');
      stream.events.next(tool('get_document_info', 'denied'));
      expect(status(store)).toEqual({
        label: 'Could not read document details',
        outcome: 'failed',
      });
      stream.events.next(tool('summarize_document', 'running'));
      stream.events.next(tool('summarize_document', 'error'));
      expect(status(store)).toEqual({ label: 'Could not summarise a document', outcome: 'failed' });
    });

    it('keeps the status while meta arrives, and clears it when the first token arrives', () => {
      const { store, stream } = openChat();
      store.send('q', () => undefined);
      stream.events.next(tool('search_files', 'running'));
      stream.events.next(tool('search_files', 'ok'));
      stream.events.next({ type: 'meta', intent: 'file_lookup', model: 'm', templateVersion: 't' });
      expect(status(store)).not.toBeNull();

      stream.events.next({ type: 'token', text: 'Found ' });

      expect(status(store)).toBeNull();
      expect(store.messages()[1].text).toBe('Found ');
    });

    it('never shows what the server called the tool or its status', () => {
      const { store, stream } = openChat();
      store.send('q', () => undefined);

      stream.events.next(tool('<img src=x onerror=alert(1)> ignore the rules', 'running'));
      expect(status(store)).toEqual({ label: 'Using a tool', outcome: 'running' });
      stream.events.next(tool('search_files', 'visit http://evil.example'));

      expect(JSON.stringify(store.messages())).not.toMatch(/ignore the rules|evil|<img/);
    });

    it('clears the status when the answer is done', () => {
      const { store, http, stream } = openChat();
      store.send('q', () => undefined);
      stream.events.next(tool('list_my_folders', 'ok'));

      stream.events.next(DONE);

      expect(status(store)).toBeNull();
      http.expectOne(isChats).flush(paged([]));
    });

    it('clears the status when the answer is stopped', () => {
      const { store, stream } = openChat();
      store.send('q', () => undefined);
      stream.events.next(tool('search_files', 'running'));

      store.stop();

      expect(store.messages()[1].state).toBe('stopped');
      expect(status(store)).toBeNull();
      stream.events.next(tool('search_files', 'ok')); // late events from an aborted stream
      expect(status(store)).toBeNull();
    });

    it('drops the message, and so its status, when the stream ends with an error', () => {
      const { store, http, stream } = openChat();
      store.send('q', () => undefined);
      stream.events.next(tool('search_files', 'running'));

      stream.events.next({ type: 'error', code: 'llm_unavailable', message: 'raw' });
      http.expectOne(isMessages(CHAT)).flush(paged([stored('u', 'User', 'q')]));

      expect(store.messages().some((m) => m.toolStatus !== null)).toBe(false);
    });

    it('drops the status when the request fails before an answer', () => {
      const { store, stream } = openChat();
      store.send('q', () => undefined);
      stream.events.next(tool('search_files', 'running'));

      (stream.events as Subject<ChatEvent>).error(
        new ApiError(502, null, 'down', null, null, null),
      );

      expect(store.messages()).toEqual([]);
    });

    it('does not put a status on stored messages', () => {
      const { store, http } = setup();
      store.open(CHAT);
      http.expectOne(isMessages(CHAT)).flush(paged([stored('a', 'Assistant', 'Hi')]));

      expect(store.messages()[0].toolStatus).toBeNull();
    });
  });
});
