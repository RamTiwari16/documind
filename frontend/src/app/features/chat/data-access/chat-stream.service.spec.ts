import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { firstValueFrom, lastValueFrom, of, throwError, toArray } from 'rxjs';
import { AuthSession } from '../../../core/auth/auth-session';
import { TokenStore } from '../../../core/auth/token-store';
import { ApiError } from '../../../core/http/api-error';
import { ChatEvent } from './chat-events';
import { ChatStream, FETCH } from './chat-stream.service';

const CHAT = '3f2c9a1e-5b7d-4c1a-9d0e-2a6b8c4d7e10';
const encoder = new TextEncoder();

const SAMPLE =
  'event: meta\ndata: {"intent":"document_question","model":"m","templateVersion":"qa.v1"}\n\n' +
  'event: token\ndata: {"text":"Hello 👋 "}\n\n' +
  'event: token\ndata: {"text":"नमस्ते [1]"}\n\n' +
  'event: citations\ndata: {"citations":[{"n":1,"documentId":"d1","fileName":"a.pdf","page":2}]}\n\n' +
  'event: done\ndata: {"tokensIn":10,"tokensOut":5,"fallbackUsed":false,"guardrailFlags":[],"messageId":"m1"}\n\n';

const EXPECTED: ChatEvent[] = [
  { type: 'meta', intent: 'document_question', model: 'm', templateVersion: 'qa.v1' },
  { type: 'token', text: 'Hello 👋 ' },
  { type: 'token', text: 'नमस्ते [1]' },
  { type: 'citations', citations: [{ n: 1, documentId: 'd1', fileName: 'a.pdf', page: 2 }] },
  {
    type: 'done',
    tokensIn: 10,
    tokensOut: 5,
    fallbackUsed: false,
    guardrailFlags: [],
    messageId: 'm1',
  },
];

function streamOf(chunks: Uint8Array[]): ReadableStream<Uint8Array> {
  return new ReadableStream({
    start(controller) {
      for (const chunk of chunks) {
        controller.enqueue(chunk);
      }

      controller.close();
    },
  });
}

const sse = (
  body: BodyInit | null,
  status = 200,
  headers: Record<string, string> = { 'Content-Type': 'text/event-stream; charset=utf-8' },
) => new Response(body, { status, headers });

const problem = (status: number, body: unknown, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/problem+json', ...headers },
  });

interface Call {
  url: string;
  init: RequestInit;
}

function setup(respond: (call: Call, index: number) => Promise<Response> | Response) {
  const calls: Call[] = [];
  const fetchFn = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const call = { url: String(input), init: init ?? {} };
    calls.push(call);
    if (init?.signal?.aborted) {
      throw new DOMException('aborted', 'AbortError');
    }

    return respond(call, calls.length - 1);
  });
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideRouter([]),
      { provide: FETCH, useValue: fetchFn },
    ],
  });
  TestBed.inject(TokenStore).set('token-1');
  return { calls, fetchFn, stream: TestBed.inject(ChatStream) };
}

describe('ChatStream', () => {
  it('posts the question with the bearer token and reads the events in order', async () => {
    const { calls, stream } = setup(() => sse(SAMPLE));

    const events = await lastValueFrom(
      stream.send(CHAT, 'What is the leave policy?').pipe(toArray()),
    );

    expect(events).toEqual(EXPECTED);
    expect(calls).toHaveLength(1);
    expect(calls[0].url).toBe(`/api/chats/${CHAT}/messages`);
    expect(calls[0].init.method).toBe('POST');
    expect(calls[0].init.body).toBe('{"content":"What is the leave policy?"}');
    const headers = calls[0].init.headers as Record<string, string>;
    expect(headers['Authorization']).toBe('Bearer token-1');
    expect(headers['Content-Type']).toBe('application/json');
    expect(headers['Accept']).toBe('text/event-stream');
    expect(headers['X-Correlation-Id']).toMatch(/^[A-Za-z0-9._-]{1,64}$/);
    expect(calls[0].init.signal).toBeInstanceOf(AbortSignal);
    expect(calls[0].url).not.toContain('token-1'); // the token travels in a header, never in the URL
  });

  it('gives the same events when the bytes are cut at every position, even inside a multi-byte character (A7)', async () => {
    const bytes = encoder.encode(SAMPLE);

    for (let cut = 0; cut <= bytes.length; cut++) {
      TestBed.resetTestingModule();
      const { stream } = setup(() => sse(streamOf([bytes.slice(0, cut), bytes.slice(cut)])));

      expect(await lastValueFrom(stream.send(CHAT, 'q').pipe(toArray()))).toEqual(EXPECTED);
    }
  });

  it('gives the same events one byte at a time', async () => {
    const bytes = encoder.encode(SAMPLE);
    const { stream } = setup(() => sse(streamOf(Array.from(bytes, (b) => new Uint8Array([b])))));

    expect(await lastValueFrom(stream.send(CHAT, 'q').pipe(toArray()))).toEqual(EXPECTED);
  });

  it('reads nothing after done', async () => {
    const { stream } = setup(() => sse(SAMPLE + 'event: token\ndata: {"text":"AFTER DONE"}\n\n'));

    const events = await lastValueFrom(stream.send(CHAT, 'q').pipe(toArray()));

    expect(events).toEqual(EXPECTED);
  });

  it('skips events it does not know and keeps the tool event for later', async () => {
    const { stream } = setup(() =>
      sse(
        'event: future\ndata: {"x":1}\n\nevent: tool\ndata: {"name":"search_files","status":"running"}\n\nevent: done\ndata: {"tokensIn":1,"tokensOut":1,"fallbackUsed":false}\n\n',
      ),
    );

    const events = await lastValueFrom(stream.send(CHAT, 'q').pipe(toArray()));

    expect(events.map((e) => e.type)).toEqual(['tool', 'done']);
  });

  describe('Stop', () => {
    it('aborts the request and the stream, and ends without an error or a later event', async () => {
      let controller!: ReadableStreamDefaultController<Uint8Array>;
      let cancelled = false;
      const body = new ReadableStream<Uint8Array>({
        start: (c) => void (controller = c),
        cancel: () => void (cancelled = true),
      });
      const { calls, stream } = setup(() => sse(body));
      const seen: ChatEvent[] = [];
      let failure: unknown = null;
      let completed = false;

      const subscription = stream.send(CHAT, 'q').subscribe({
        next: (e) => seen.push(e),
        error: (e: unknown) => (failure = e),
        complete: () => (completed = true),
      });
      await vi.waitFor(() => expect(calls).toHaveLength(1));
      controller.enqueue(encoder.encode('event: token\ndata: {"text":"Par"}\n\n'));
      await vi.waitFor(() => expect(seen).toHaveLength(1));

      subscription.unsubscribe();
      expect((calls[0].init.signal as AbortSignal).aborted).toBe(true);
      await vi.waitFor(() => expect(cancelled).toBe(true));
      try {
        controller.enqueue(encoder.encode('event: token\ndata: {"text":"tial"}\n\n'));
      } catch {
        // the stream is already closed: that is the point
      }
      await new Promise((resolve) => setTimeout(resolve, 20));

      expect(seen).toEqual([{ type: 'token', text: 'Par' }]);
      expect(failure).toBeNull();
      expect(completed).toBe(false);
    });

    it('aborts before the response arrives without reporting a failure', async () => {
      const { calls, stream } = setup(
        (call) =>
          new Promise<Response>((_resolve, reject) =>
            call.init.signal?.addEventListener('abort', () =>
              reject(new DOMException('aborted', 'AbortError')),
            ),
          ),
      );
      let failure: unknown = null;

      const subscription = stream
        .send(CHAT, 'q')
        .subscribe({ error: (e: unknown) => (failure = e) });
      await vi.waitFor(() => expect(calls).toHaveLength(1));
      subscription.unsubscribe();
      await new Promise((resolve) => setTimeout(resolve, 20));

      expect(failure).toBeNull();
    });
  });

  describe('a stream that goes wrong', () => {
    it('reports an answer that ends with neither done nor error as interrupted', async () => {
      const { stream } = setup(() => sse('event: token\ndata: {"text":"Half an ans"}\n\n'));

      const events = await lastValueFrom(stream.send(CHAT, 'q').pipe(toArray()));

      expect(events.map((e) => e.type)).toEqual(['token', 'error']);
      expect(events[1]).toMatchObject({ type: 'error', code: 'interrupted' });
    });

    it('reports a connection that drops in the middle as interrupted', async () => {
      // One chunk arrives; the next read fails (an errored stream throws away what is still queued, so this is pull-based).
      let sent = false;
      const body = new ReadableStream<Uint8Array>({
        pull(controller) {
          if (sent) {
            controller.error(new TypeError('network error'));
          } else {
            sent = true;
            controller.enqueue(encoder.encode('event: token\ndata: {"text":"a"}\n\n'));
          }
        },
      });
      const { stream } = setup(() => sse(body));

      const events = await lastValueFrom(stream.send(CHAT, 'q').pipe(toArray()));

      expect(events.map((e) => e.type)).toEqual(['token', 'error']);
      expect(events[1]).toMatchObject({ code: 'interrupted' });
    });

    it.each([
      ['an event that is not JSON', 'event: token\ndata: {not json}\n\n'],
      ['a token without text', 'event: token\ndata: {"text":7}\n\n'],
      [
        'a citation without a page',
        'event: citations\ndata: {"citations":[{"n":1,"documentId":"d","fileName":"a"}]}\n\n',
      ],
      ['a done without counts', 'event: done\ndata: {"fallbackUsed":false}\n\n'],
      ['an event whose data is an array', 'event: token\ndata: ["a"]\n\n'],
      ['an endless frame', 'event: token\ndata: ' + 'x'.repeat(1_100_000) + '\n\n'],
    ])('treats %s as a protocol error, like an error event', async (_name, text) => {
      const { stream } = setup(() => sse(text));

      const events = await lastValueFrom(stream.send(CHAT, 'q').pipe(toArray()));

      expect(events).toEqual([
        { type: 'error', code: 'protocol_error', message: 'The answer could not be read.' },
      ]);
    });

    it('treats a 200 that is not an event stream (a proxy error page) as a protocol error', async () => {
      const { stream } = setup(
        () =>
          new Response('<html>Bad gateway</html>', {
            status: 200,
            headers: { 'Content-Type': 'text/html' },
          }),
      );

      const events = await lastValueFrom(stream.send(CHAT, 'q').pipe(toArray()));

      expect(events).toEqual([
        { type: 'error', code: 'protocol_error', message: 'The answer could not be read.' },
      ]);
    });

    it('passes the error event of the server on as it is', async () => {
      const { stream } = setup(() =>
        sse(
          'event: error\ndata: {"code":"llm_unavailable","message":"The assistant is busy."}\n\n',
        ),
      );

      const events = await lastValueFrom(stream.send(CHAT, 'q').pipe(toArray()));

      expect(events).toEqual([
        { type: 'error', code: 'llm_unavailable', message: 'The assistant is busy.' },
      ]);
    });
  });

  describe('a request that fails before the first byte', () => {
    it('makes an ApiError of a 429, with how long to wait', async () => {
      const { stream } = setup(() =>
        problem(429, { code: 'Chat.RateLimited', detail: 'Slow down.' }, { 'Retry-After': '12' }),
      );

      const failure = await firstValueFrom(stream.send(CHAT, 'q')).catch((e: unknown) => e);

      expect(failure).toBeInstanceOf(ApiError);
      expect(failure).toMatchObject({
        status: 429,
        code: 'Chat.RateLimited',
        message: 'Slow down.',
        retryAfterSeconds: 12,
      });
    });

    it.each([404, 400, 502])('makes an ApiError of a %i with the server words', async (status) => {
      const { stream } = setup(() => problem(status, { detail: 'Server words.' }));

      const failure = await firstValueFrom(stream.send(CHAT, 'q')).catch((e: unknown) => e);

      expect(failure).toMatchObject({ status, message: 'Server words.' });
    });

    it('makes an ApiError of an HTML error page, with the words for the status', async () => {
      const { stream } = setup(
        () =>
          new Response('<html>nginx</html>', {
            status: 502,
            headers: { 'Content-Type': 'text/html' },
          }),
      );

      const failure = await firstValueFrom(stream.send(CHAT, 'q')).catch((e: unknown) => e);

      expect(failure).toMatchObject({
        status: 502,
        message: 'The service is not available right now. Please try again shortly.',
      });
    });

    it('makes a network failure an ApiError with status 0', async () => {
      const { stream } = setup(() => {
        throw new TypeError('Failed to fetch');
      });

      const failure = await firstValueFrom(stream.send(CHAT, 'q')).catch((e: unknown) => e);

      expect(failure).toMatchObject({ status: 0 });
    });

    it('refuses a chat id that is not a GUID without calling the server (it comes from the address bar)', async () => {
      const { fetchFn, stream } = setup(() => sse(SAMPLE));

      const failure = await firstValueFrom(stream.send('../../admin/users', 'q')).catch(
        (e: unknown) => e,
      );

      expect(failure).toMatchObject({ status: 404 });
      expect(fetchFn).not.toHaveBeenCalled();
    });
  });

  describe('an expired token', () => {
    it('refreshes once and asks again with the new token, before any byte was read', async () => {
      const { calls, stream } = setup((_call, index) =>
        index === 0 ? problem(401, { detail: 'expired' }) : sse(SAMPLE),
      );
      const refresh = vi
        .spyOn(TestBed.inject(AuthSession), 'refresh')
        .mockReturnValue(of('token-2'));

      const events = await lastValueFrom(stream.send(CHAT, 'q').pipe(toArray()));

      expect(events).toEqual(EXPECTED);
      expect(refresh).toHaveBeenCalledOnce();
      expect(calls).toHaveLength(2);
      expect((calls[0].init.headers as Record<string, string>)['Authorization']).toBe(
        'Bearer token-1',
      );
      expect((calls[1].init.headers as Record<string, string>)['Authorization']).toBe(
        'Bearer token-2',
      );
    });

    it('ends the session and fails with 401 when the second try is refused too', async () => {
      const { calls, stream } = setup(() => problem(401, { detail: 'expired' }));
      vi.spyOn(TestBed.inject(AuthSession), 'refresh').mockReturnValue(of('token-2'));
      const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);

      const failure = await firstValueFrom(stream.send(CHAT, 'q')).catch((e: unknown) => e);

      expect(failure).toMatchObject({ status: 401 });
      expect(calls).toHaveLength(2); // not a third
      expect(navigate).toHaveBeenCalledWith(['/login'], expect.anything());
    });

    it('goes to the login page and fails with 401 when the refresh is refused', async () => {
      const { calls, stream } = setup(() => problem(401, { detail: 'expired' }));
      vi.spyOn(TestBed.inject(AuthSession), 'refresh').mockReturnValue(
        throwError(() => new ApiError(401, null, 'gone', null, null, null)),
      );
      const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);

      const failure = await firstValueFrom(stream.send(CHAT, 'q')).catch((e: unknown) => e);

      expect(failure).toMatchObject({ status: 401 });
      expect(calls).toHaveLength(1);
      expect(navigate).toHaveBeenCalledWith(['/login'], expect.anything());
    });

    // Found in review (round 3): the same rules as the HTTP interceptor. A question typed after sign-out (the page was still up), or one
    // made for a user who has since signed out, must not start a refresh: it would sign the client back in with a cookie that may be live.
    it('does not refresh when no token was sent: nobody is signed in, so there is no session to renew', async () => {
      const { calls, stream } = setup(() => problem(401, { detail: 'no token' }));
      TestBed.inject(TokenStore).clear();
      const refresh = vi.spyOn(TestBed.inject(AuthSession), 'refresh');

      const failure = await firstValueFrom(stream.send(CHAT, 'q')).catch((e: unknown) => e);

      expect(failure).toMatchObject({ status: 401 });
      expect(refresh).not.toHaveBeenCalled();
      expect(calls).toHaveLength(1);
      expect((calls[0].init.headers as Record<string, string>)['Authorization']).toBeUndefined();
    });

    it('does not refresh or ask again when the user signed out while the question was on its way', async () => {
      const { calls, stream } = setup(() => {
        TestBed.inject(AuthSession).endSession(); // she signs out while the request is out
        return problem(401, { detail: 'expired' });
      });
      const refresh = vi.spyOn(TestBed.inject(AuthSession), 'refresh');

      const failure = await firstValueFrom(stream.send(CHAT, 'q')).catch((e: unknown) => e);

      expect(failure).toMatchObject({ status: 401 });
      expect(refresh).not.toHaveBeenCalled();
      expect(calls).toHaveLength(1);
    });

    it("does not end the next user's session when its second try is refused after the user changed", async () => {
      const { calls, stream } = setup((_call, index) => {
        if (index === 1) {
          TestBed.inject(AuthSession).endSession(); // signed out (and somebody else in) while the second try is out
        }

        return problem(401, { detail: 'expired' });
      });
      const session = TestBed.inject(AuthSession);
      vi.spyOn(session, 'refresh').mockReturnValue(of('token-2'));
      const expire = vi.spyOn(session, 'expire');

      const failure = await firstValueFrom(stream.send(CHAT, 'q')).catch((e: unknown) => e);

      expect(failure).toMatchObject({ status: 401 });
      expect(calls).toHaveLength(2);
      expect(expire).not.toHaveBeenCalled();
    });
  });
});
