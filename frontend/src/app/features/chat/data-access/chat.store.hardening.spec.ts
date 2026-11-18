import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Observable, Subject } from 'rxjs';
import { ApiError } from '../../../core/http/api-error';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import { ChatEvent } from './chat-events';
import { ChatStream } from './chat-stream.service';
import { ChatStore } from './chat.store';

const CHAT = '3f2c9a1e-5b7d-4c1a-9d0e-2a6b8c4d7e10';
const messagesUrl = (r: { url: string; method: string }) =>
  r.url === `/api/chats/${CHAT}/messages` && r.method === 'GET';
const empty = { items: [], page: 1, pageSize: 200, totalCount: 0 };

class FakeStream {
  events = new Subject<ChatEvent>();
  readonly asked: string[] = [];

  send(_chatId: string, content: string): Observable<ChatEvent> {
    this.asked.push(content);
    this.events = new Subject<ChatEvent>();
    return this.events.asObservable();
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

function openChat() {
  const world = setup();
  world.store.open(CHAT);
  world.http.expectOne(messagesUrl).flush(empty);
  return world;
}

// Found in review: Stop while the chat is being created, a refused send that left its bubbles behind, a loading bar that never stopped,
// an id from the address bar that went into a URL, and an error code that is the name of an object property.
describe('ChatStore: hardening', () => {
  afterEach(() => {
    try {
      controller?.verify();
    } finally {
      controller = null;
      TestBed.resetTestingModule();
    }
  });

  describe('Stop while the chat is still being created', () => {
    it('cancels the creation, sends nothing and gives the question back', () => {
      const { store, http, stream } = setup();

      store.send('hello', () => undefined);
      expect(store.status()).toBe('sending');
      store.stop();

      expect(http.expectOne((r) => r.method === 'POST' && r.url === '/api/chats').cancelled).toBe(
        true,
      );
      expect(store.status()).toBe('idle');
      expect(store.unsentQuestion()).toBe('hello');
      expect(stream.asked).toEqual([]);
    });

    it('lets the user ask again afterwards', () => {
      const { store, http } = setup();
      store.send('hello', () => undefined);
      store.stop();

      store.send('hello again', () => undefined);

      const posts = http.match((r) => r.method === 'POST');
      expect(posts.map((p) => p.cancelled)).toEqual([true, false]);
      expect(store.status()).toBe('sending');
      posts[1].flush(
        {
          id: CHAT,
          title: 'New chat',
          createdAt: '2026-11-17T10:00:00Z',
          updatedAt: '2026-11-17T10:00:00Z',
        },
        { status: 201, statusText: 'Created' },
      );
    });
  });

  describe('a send that fails', () => {
    it('takes its own bubbles away with it, so sending the question again does not show it twice', () => {
      const { store, stream } = openChat();
      store.send('my question', () => undefined);
      expect(store.messages()).toHaveLength(2);

      stream.events.error(new ApiError(429, null, 'slow down', null, null, 5));

      expect(store.messages()).toEqual([]);
      expect(store.unsentQuestion()).toBe('my question');

      store.send('my question', () => undefined);
      expect(store.messages().filter((m) => m.role === 'user')).toHaveLength(1);
    });

    it('keeps the earlier conversation, taking away only the attempt that failed', () => {
      const { store, stream } = openChat();
      store.send('first', () => undefined);
      stream.events.next({ type: 'token', text: 'answer' });
      stream.events.next({
        type: 'done',
        tokensIn: 1,
        tokensOut: 1,
        fallbackUsed: false,
        guardrailFlags: [],
        messageId: 'm1',
      });
      controller
        ?.match((r) => r.url === '/api/chats')
        .forEach((r) => r.flush({ items: [], page: 1, pageSize: 50, totalCount: 0 }));

      store.send('second', () => undefined);
      stream.events.error(new ApiError(502, null, 'down', null, null, null));

      expect(store.messages().map((m) => m.text)).toEqual(['first', 'answer']);
    });
  });

  describe('opening a conversation', () => {
    it('does not leave the loading bar on when the conversation that was loading is closed', () => {
      const { store, http } = setup();
      store.open(CHAT);
      const late = http.expectOne(messagesUrl);
      expect(store.messagesLoading()).toBe(true);

      store.open(null); // "New chat", quickly
      expect(store.messagesLoading()).toBe(false);
      late.flush({
        ...empty,
        items: [
          {
            id: 'x',
            role: 'User',
            content: 'old',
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
        totalCount: 1,
      });

      expect(store.messagesLoading()).toBe(false);
      expect(store.messages()).toEqual([]);
    });

    it.each([
      '../../admin/users',
      '..%2F..%2Fadmin',
      'abc',
      '3f2c9a1e-5b7d-4c1a-9d0e-2a6b8c4d7e10/extra',
    ])(
      'asks the server nothing for %s (it came from the address bar and would go into a URL path)',
      (id) => {
        const { store, http } = setup();

        store.open(id);

        http.expectNone(() => true);
        expect(store.messagesError()).toBe('That chat was not found.');
        expect(store.messagesLoading()).toBe(false);
      },
    );
  });

  it.each(['constructor', '__proto__', 'toString', 'hasOwnProperty'])(
    'treats the error code "%s" as an unknown code, not as a property of the table of messages',
    (code) => {
      const { store, http, stream } = openChat();
      store.send('q', () => undefined);

      stream.events.next({ type: 'error', code, message: 'The server said this.' });
      http.expectOne(messagesUrl).flush(empty);

      expect(store.sendError()).toBe('The server said this.');
    },
  );
});
