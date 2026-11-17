import { HttpErrorResponse, HttpHeaders } from '@angular/common/http';
import { Injectable, InjectionToken, inject } from '@angular/core';
import { Observable, firstValueFrom } from 'rxjs';
import { AuthSession } from '../../../core/auth/auth-session';
import { TokenStore } from '../../../core/auth/token-store';
import { ApiError, toApiError } from '../../../core/http/api-error';
import { CORRELATION_HEADER } from '../../../core/http/correlation.interceptor';
import { isGuid } from '../../../shared/util/guid';
import { ChatEvent, ProtocolError, parseChatEvent } from './chat-events';
import { SseFrame, SseFrameTooLargeError, SseParser } from './sse-parser';

/** `fetch`, injectable so tests can hand over a stream they control. This is the only place in the app that calls it. */
export const FETCH = new InjectionToken<typeof fetch>('FETCH', {
  providedIn: 'root',
  factory: () => (input, init) => globalThis.fetch(input, init),
});

/**
 * Asks a question and streams the answer (ADR-014). `fetch` with a `ReadableStream`, because EventSource cannot send the Authorization
 * header. Unsubscribing aborts the request: that is the Stop button. A stream that ends with neither `done` nor `error` becomes an
 * `error` event (`interrupted`), so a screen never waits for an answer that has silently died.
 *
 * Before the first byte only, a 401 refreshes the token once and retries once, like the HTTP interceptor does (ADR-013).
 */
@Injectable({ providedIn: 'root' })
export class ChatStream {
  private readonly fetchFn = inject(FETCH);
  private readonly tokens = inject(TokenStore);
  private readonly session = inject(AuthSession);

  send(chatId: string, content: string): Observable<ChatEvent> {
    return new Observable<ChatEvent>((subscriber) => {
      const controller = new AbortController();

      this.run(chatId, content, controller.signal, (event) => subscriber.next(event)).then(
        () => subscriber.complete(),
        (failure: unknown) => {
          if (!controller.signal.aborted) {
            subscriber.error(failure);
          }
        },
      );

      return () => controller.abort();
    });
  }

  private async run(
    chatId: string,
    content: string,
    signal: AbortSignal,
    emit: (event: ChatEvent) => void,
  ): Promise<void> {
    if (!isGuid(chatId)) {
      throw new ApiError(404, null, 'That chat was not found.', null, null, null);
    }

    // The same rules as the HTTP interceptor (ADR-013): a request belongs to the sign-in it was made under, and with no token there is no
    // session to renew (refreshing would sign a signed-out client back in).
    const usedToken = this.tokens.token();
    const epoch = this.session.epoch();
    let response = await this.post(chatId, content, signal, usedToken);
    if (response.status === 401 && usedToken !== null && this.session.epoch() === epoch) {
      const token = await this.refreshToken();
      response = await this.post(chatId, content, signal, token);
      if (response.status === 401 && this.session.epoch() === epoch) {
        this.session.expire();
      }
    }

    if (!response.ok) {
      throw await toError(response);
    }

    if (
      !(response.headers.get('Content-Type') ?? '').toLowerCase().startsWith('text/event-stream') ||
      response.body === null
    ) {
      emit({ type: 'error', code: 'protocol_error', message: 'The answer could not be read.' });
      return;
    }

    await this.read(response.body, signal, emit);
  }

  private post(
    chatId: string,
    content: string,
    signal: AbortSignal,
    token: string | null,
  ): Promise<Response> {
    const headers: Record<string, string> = {
      'Content-Type': 'application/json',
      Accept: 'text/event-stream',
      [CORRELATION_HEADER]: crypto.randomUUID(),
    };
    if (token !== null) {
      headers['Authorization'] = `Bearer ${token}`;
    }

    return this.fetchFn(`/api/chats/${encodeURIComponent(chatId)}/messages`, {
      method: 'POST',
      headers,
      body: JSON.stringify({ content }),
      signal,
      cache: 'no-store',
      credentials: 'same-origin',
    }).catch((failure: unknown) => {
      if (signal.aborted) {
        throw failure;
      }

      // fetch rejects only when it could not talk to the server at all.
      throw new ApiError(
        0,
        null,
        'The server could not be reached. Check your connection and try again.',
        null,
        null,
        null,
      );
    });
  }

  private async refreshToken(): Promise<string> {
    try {
      return await firstValueFrom(this.session.refresh());
    } catch (failure) {
      if (!this.session.isAuthenticated()) {
        this.session.redirectToLogin();
      }

      throw failure;
    }
  }

  private async read(
    body: ReadableStream<Uint8Array>,
    signal: AbortSignal,
    emit: (event: ChatEvent) => void,
  ): Promise<void> {
    const reader = body.getReader();
    const decoder = new TextDecoder();
    const parser = new SseParser();
    const onAbort = (): void => void reader.cancel().catch(() => undefined);
    signal.addEventListener('abort', onAbort, { once: true });

    // True once the answer is over (done or error): nothing after it is read.
    const deliver = (frames: readonly SseFrame[]): boolean => {
      for (const frame of frames) {
        const event = parseChatEvent(frame);
        if (event === null) {
          continue;
        }

        emit(event);
        if (event.type === 'done' || event.type === 'error') {
          return true;
        }
      }

      return false;
    };

    try {
      for (;;) {
        const { done, value } = await reader.read();
        if (done) {
          // The last bytes: a character the decoder was holding back, and a line ending the parser was waiting on.
          if (deliver([...parser.push(decoder.decode()), ...parser.end()])) {
            return;
          }

          break;
        }

        // `stream: true` holds back the first bytes of a character that is split between two chunks.
        if (deliver(parser.push(decoder.decode(value, { stream: true })))) {
          await reader.cancel().catch(() => undefined);
          return;
        }
      }

      if (!signal.aborted) {
        emit({
          type: 'error',
          code: 'interrupted',
          message: 'The answer was cut off before it was finished.',
        });
      }
    } catch (failure) {
      if (signal.aborted) {
        return;
      }

      if (failure instanceof ProtocolError || failure instanceof SseFrameTooLargeError) {
        await reader.cancel().catch(() => undefined);
        emit({ type: 'error', code: 'protocol_error', message: 'The answer could not be read.' });
        return;
      }

      // The connection dropped in the middle of the answer.
      emit({
        type: 'error',
        code: 'interrupted',
        message: 'The answer was cut off before it was finished.',
      });
    } finally {
      signal.removeEventListener('abort', onAbort);
    }
  }
}

/** The same ApiError the HTTP interceptor makes, for a failed `fetch` response (a ProblemDetails body, Retry-After, the correlation id). */
async function toError(response: Response): Promise<ApiError> {
  let body: unknown = null;
  try {
    body = await response.json();
  } catch {
    // not JSON (an HTML error page from a proxy, say): the words for the status will do
  }

  return toApiError(
    new HttpErrorResponse({
      status: response.status,
      error: body,
      headers: new HttpHeaders(headersOf(response)),
    }),
  );
}

function headersOf(response: Response): Record<string, string> {
  const result: Record<string, string> = {};
  for (const name of ['Retry-After', CORRELATION_HEADER]) {
    const value = response.headers.get(name);
    if (value !== null) {
      result[name] = value;
    }
  }

  return result;
}
