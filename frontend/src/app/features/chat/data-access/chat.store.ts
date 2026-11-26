import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { Observable, Subscription, map, of } from 'rxjs';
import { ChatsService as ChatsApi } from '../../../core/api/generated/chats/chats.service';
import { ApiError, messageOf } from '../../../core/http/api-error';
import type { AiCitation, ChatMessageItem, ChatSummary } from '../../../shared/api/models';
import { isGuid } from '../../../shared/util/guid';
import { ChatEvent } from './chat-events';
import { ChatStream } from './chat-stream.service';
import { ToolStatusView, toolStatusOf } from './tool-status';

/** A question is at most this long (the API refuses more). Checked here only to spare a round trip. */
export const MAX_QUESTION_CHARS = 2_000;

export type MessageState = 'complete' | 'streaming' | 'stopped';

/** One message as the screen shows it. The assistant's text is markdown and must be rendered through `shared/markdown`. */
export interface ChatMessageView {
  readonly key: string;
  readonly role: 'user' | 'assistant';
  readonly text: string;
  readonly citations: readonly AiCitation[];
  readonly state: MessageState;
  /** The tool the answer is waiting on (M6), in fixed words. Set only while the answer has no text; `null` otherwise. */
  readonly toolStatus: ToolStatusView | null;
}

/** What each error code of the stream means for a person. The relay sends its own fixed text for these (ADR-011), so none of it is model output. */
const ERROR_WORDS: Readonly<Record<string, string>> = {
  llm_unavailable: 'The assistant is not available right now. Please try again in a moment.',
  llm_timeout: 'The assistant took too long to answer. Please try again.',
  answer_blocked:
    'That answer was held back because it could not be checked against your documents. Try rephrasing your question.',
  canary_leaked:
    'That answer was held back because it could not be checked against your documents. Try rephrasing your question.',
  permission_leak_blocked:
    'That answer was held back because it could not be checked against your documents. Try rephrasing your question.',
  citation_document_missing:
    'That answer was held back because one of its sources is no longer available. Please ask again.',
  citation_document_not_ready:
    'That answer was held back because one of its sources is being processed. Please ask again in a moment.',
  interrupted: 'The answer was cut off before it was finished. Please ask again.',
  protocol_error: 'The answer could not be read. Please ask again.',
  internal_error: 'Something went wrong while answering. Please try again.',
};

/**
 * The chat screen's state: the list of chats, the open conversation, and the answer that is streaming in (ADR-014).
 * Provided by the chat shell component (`ChatShell`): it survives the page being re-created when a new chat gets its address, and it is
 * destroyed (aborting a running answer and dropping every message) when the user leaves the chat area or the session ends. NOT a route
 * provider: route injectors are never destroyed (ADR-013, "Found in review").
 */
@Injectable()
export class ChatStore {
  private readonly api = inject(ChatsApi);
  private readonly stream = inject(ChatStream);

  private active: Subscription | null = null;
  /** Creating the chat (before the question can be sent); Stop must be able to cancel it too. */
  private creating: { subscription: Subscription; question: string } | null = null;
  /** The bubbles of the question being asked, so a failed send takes them away again. */
  private pending: { user: string; assistant: string } | null = null;
  private counter = 0;

  readonly chats = signal<readonly ChatSummary[]>([]);
  readonly chatsLoading = signal(false);
  readonly chatsError = signal<string | null>(null);

  readonly chatId = signal<string | null>(null);
  readonly messages = signal<readonly ChatMessageView[]>([]);
  readonly messagesLoading = signal(false);
  readonly messagesError = signal<string | null>(null);

  /** 'sending' covers creating the chat and waiting for the first byte; 'streaming' is the answer arriving. */
  readonly status = signal<'idle' | 'sending' | 'streaming'>('idle');
  readonly busy = computed(() => this.status() !== 'idle');
  readonly sendError = signal<string | null>(null);
  /** The question that could not be sent, so the page can put it back in the box instead of losing it. */
  readonly unsentQuestion = signal<string | null>(null);

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      this.active?.unsubscribe();
      this.creating?.subscription.unsubscribe();
    });
  }

  loadChats(): void {
    this.chatsLoading.set(true);
    this.chatsError.set(null);
    this.api.listMyChats({ page: 1, pageSize: 50 }).subscribe({
      next: (page) => {
        this.chats.set(page.items);
        this.chatsLoading.set(false);
      },
      error: (failure: unknown) => {
        this.chatsError.set(messageOf(failure));
        this.chatsLoading.set(false);
      },
    });
  }

  /** Shows a conversation (or the empty "new chat" when `id` is null). Does nothing when it is already the open one. */
  open(id: string | null): void {
    if (id === this.chatId()) {
      return;
    }

    this.stop();
    this.chatId.set(id);
    this.messages.set([]);
    this.messagesError.set(null);
    this.messagesLoading.set(false); // an answer still on its way for the chat that was open must not leave the bar spinning
    this.sendError.set(null);
    if (id === null) {
      return;
    }

    if (!isGuid(id)) {
      // It comes from the address bar. Not a GUID cannot be a chat, so nothing is asked of the server (the id would go into a URL path).
      this.messagesError.set('That chat was not found.');
      return;
    }

    this.loadMessages(id);
  }

  /**
   * Asks a question. Without an open chat one is created first and `onCreated` is told its id (the page puts it in the address).
   * Nothing is sent for an empty question, while an answer is still arriving, or for one over the limit.
   */
  send(question: string, onCreated: (chatId: string) => void): void {
    const text = question.trim();
    if (text.length === 0 || this.busy()) {
      return;
    }

    if (text.length > MAX_QUESTION_CHARS) {
      this.sendError.set(
        `Questions can be at most ${MAX_QUESTION_CHARS.toLocaleString('en')} characters.`,
      );
      this.unsentQuestion.set(question);
      return;
    }

    this.sendError.set(null);
    this.unsentQuestion.set(null);
    this.status.set('sending');
    const subscription = this.ensureChat(onCreated).subscribe({
      next: (chatId) => {
        this.creating = null;
        this.ask(chatId, text);
      },
      error: (failure: unknown) => {
        this.creating = null;
        this.fail(failure, text);
      },
    });
    // A synchronous answer (an existing chat) has already cleared it above.
    this.creating = subscription.closed ? null : { subscription, question: question };
  }

  /** The page has put the unsent question back in the box. */
  acknowledgeUnsent(): void {
    this.unsentQuestion.set(null);
  }

  /** The Stop button: aborts the request. What has arrived stays on screen, marked as not saved. */
  stop(): void {
    if (this.creating !== null) {
      // Stopped before the question was even sent: nothing was asked, so the question goes back in the box.
      this.creating.subscription.unsubscribe();
      this.unsentQuestion.set(this.creating.question);
      this.creating = null;
      this.status.set('idle');
      return;
    }

    if (this.active === null) {
      return;
    }

    this.active.unsubscribe();
    this.active = null;
    this.messages.update((list) =>
      list.map((m) => (m.state === 'streaming' ? { ...m, state: 'stopped', toolStatus: null } : m)),
    );
    this.status.set('idle');
  }

  deleteChat(id: string): void {
    this.api.deleteChat(id).subscribe({
      complete: () => {
        this.chats.update((list) => list.filter((c) => c.id !== id));
        if (this.chatId() === id) {
          this.stop();
          this.chatId.set(null);
          this.messages.set([]);
        }
      },
      error: (failure: unknown) => this.chatsError.set(messageOf(failure)),
    });
  }

  private ensureChat(onCreated: (chatId: string) => void): Observable<string> {
    const existing = this.chatId();
    if (existing !== null) {
      return of(existing);
    }

    return this.api.createChat({ title: null }).pipe(
      map((chat) => {
        this.chats.update((list) => [chat, ...list]);
        this.chatId.set(chat.id);
        onCreated(chat.id);
        return chat.id;
      }),
    );
  }

  private ask(chatId: string, text: string): void {
    const n = ++this.counter;
    this.pending = { user: `u${n}`, assistant: `a${n}` };
    this.messages.update((list) => [
      ...list,
      { key: `u${n}`, role: 'user', text, citations: [], state: 'complete', toolStatus: null },
      {
        key: `a${n}`,
        role: 'assistant',
        text: '',
        citations: [],
        state: 'streaming',
        toolStatus: null,
      },
    ]);

    this.active = this.stream.send(chatId, text).subscribe({
      next: (event) => this.handle(event, chatId),
      error: (failure: unknown) => this.fail(failure, text),
    });
  }

  private handle(event: ChatEvent, chatId: string): void {
    switch (event.type) {
      case 'token':
        this.status.set('streaming');
        this.patchStreaming((m) => ({ ...m, text: m.text + event.text, toolStatus: null }));
        break;
      case 'tool':
        // Only the words from `toolStatusOf` get into the view: nothing the server wrote is kept. Once text is on screen the line is gone.
        this.patchStreaming((m) =>
          m.text === '' ? { ...m, toolStatus: toolStatusOf(event.name, event.status) } : m,
        );
        break;
      case 'citations':
        this.patchStreaming((m) => ({ ...m, citations: event.citations }));
        break;
      case 'done':
        this.patchStreaming((m) => ({ ...m, state: 'complete', toolStatus: null }));
        this.finish();
        this.loadChats(); // the first question gave the chat its title
        break;
      case 'error':
        this.discardAndReload(
          chatId,
          (Object.hasOwn(ERROR_WORDS, event.code) ? ERROR_WORDS[event.code] : undefined) ??
            event.message,
        );
        break;
      default:
        break; // meta: nothing to show
    }
  }

  /**
   * An error after tokens means "discard what was streamed" (ADR-011, A12): the filter's last check failed, and the server stored its
   * fixed fallback text instead. So the partial answer is dropped and the stored conversation is read again: the screen shows exactly what
   * was saved, not what happened to stream.
   */
  private discardAndReload(chatId: string, words: string): void {
    this.messages.update((list) => list.filter((m) => m.state !== 'streaming'));
    this.sendError.set(words);
    this.finish();
    this.loadMessages(chatId);
  }

  /**
   * The question could not be answered and the question goes back in the box, so the bubbles of this attempt (the question and the empty
   * answer) go away too: otherwise sending it again shows the same question twice. If the server did save it (a 502 comes after the save),
   * it shows up the next time the conversation is read.
   */
  private fail(failure: unknown, question: string): void {
    const pending = this.pending;
    this.messages.update((list) =>
      list.filter(
        (m) => m.state !== 'streaming' && m.key !== pending?.user && m.key !== pending?.assistant,
      ),
    );
    this.sendError.set(sendFailureWords(failure));
    this.unsentQuestion.set(question);
    this.finish();
  }

  private finish(): void {
    this.active?.unsubscribe();
    this.active = null;
    this.pending = null;
    this.status.set('idle');
  }

  private patchStreaming(change: (message: ChatMessageView) => ChatMessageView): void {
    this.messages.update((list) => list.map((m) => (m.state === 'streaming' ? change(m) : m)));
  }

  private loadMessages(chatId: string): void {
    this.messagesLoading.set(true);
    this.api.getChatMessages(chatId, { page: 1, pageSize: 200 }).subscribe({
      next: (page) => {
        if (this.chatId() !== chatId) {
          return;
        }

        this.messages.set(page.items.map((item) => toView(item)));
        this.messagesLoading.set(false);
      },
      error: (failure: unknown) => {
        if (this.chatId() === chatId) {
          this.messagesError.set(messageOf(failure));
          this.messagesLoading.set(false);
        }
      },
    });
  }
}

function toView(item: ChatMessageItem): ChatMessageView {
  return {
    key: item.id,
    role: item.role === 'User' ? 'user' : 'assistant',
    text: item.content,
    citations: item.citations ?? [],
    state: 'complete',
    toolStatus: null,
  };
}

function sendFailureWords(failure: unknown): string {
  if (failure instanceof ApiError && failure.status === 429) {
    return failure.retryAfterSeconds === null
      ? 'You are asking too quickly. Please wait a moment.'
      : `You are asking too quickly. Please try again in ${failure.retryAfterSeconds} seconds.`;
  }

  return messageOf(failure);
}
