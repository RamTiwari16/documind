import {
  ChangeDetectionStrategy,
  Component,
  ElementRef,
  computed,
  effect,
  inject,
  input,
  signal,
} from '@angular/core';
import type { AiCitation } from '../../../shared/api/models';
import { MarkdownViewComponent } from '../../../shared/markdown/markdown-view.component';

/** What the list needs of a message; the chat store's messages have this shape. */
export interface MessageView {
  readonly key: string;
  readonly role: 'user' | 'assistant';
  readonly text: string;
  readonly citations: readonly AiCitation[];
  readonly state: 'complete' | 'streaming' | 'stopped';
}

/**
 * The conversation. A person's own text is shown as text. The assistant's markdown goes through the safe renderer (A9): nothing here
 * assigns HTML. A `[n]` is a button only for a source the server sent, and clicking it highlights that source below the answer.
 */
@Component({
  selector: 'app-message-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MarkdownViewComponent],
  host: { '(scroll)': 'onScroll()' },
  styles: `
    :host {
      display: block;
      overflow-y: auto;
      max-height: 60vh;
      padding: 0.5rem 0.25rem;
    }
    ol {
      list-style: none;
      margin: 0;
      padding: 0;
      display: grid;
      gap: 0.75rem;
    }
    .message {
      padding: 0.75rem 1rem;
      border-radius: 1rem;
      max-width: 48rem;
    }
    .user {
      justify-self: end;
      background: var(--mat-sys-primary-container);
      color: var(--mat-sys-on-primary-container);
      white-space: pre-wrap;
      overflow-wrap: anywhere;
    }
    .assistant {
      justify-self: start;
      background: var(--mat-sys-surface-container);
    }
    .who {
      display: block;
      font: var(--mat-sys-label-small);
      margin-bottom: 0.25rem;
    }
    .note {
      margin: 0.5rem 0 0;
      font: var(--mat-sys-body-small);
    }
    .sources {
      margin: 0.75rem 0 0;
      padding: 0;
      list-style: none;
      font: var(--mat-sys-body-small);
    }
    .sources li {
      padding: 0.15rem 0.35rem;
      border-radius: 0.35rem;
      overflow-wrap: anywhere;
    }
    .sources li.highlight {
      background: var(--mat-sys-tertiary-container);
      color: var(--mat-sys-on-tertiary-container);
    }
  `,
  template: `
    <p class="visually-hidden" role="status">{{ announcement() }}</p>
    <ol aria-label="Conversation" [attr.aria-busy]="busy()">
      @for (message of messages(); track message.key) {
        <li
          class="message"
          [class.user]="message.role === 'user'"
          [class.assistant]="message.role === 'assistant'"
        >
          @if (message.role === 'user') {
            <span class="who muted">You</span>
            {{ message.text }}
          } @else {
            <span class="who muted">DocuMind</span>
            <app-markdown
              [text]="message.text"
              [citations]="numbers(message)"
              (citationSelected)="highlight(message.key, $event)"
            />
            @if (message.state === 'streaming' && message.text === '') {
              <span class="muted">Thinking…</span>
            }
            @if (message.state === 'stopped') {
              <p class="note muted">Stopped. This partial answer was not saved.</p>
            }
            @if (message.citations.length > 0) {
              <ol class="sources" aria-label="Sources">
                @for (source of message.citations; track source.n) {
                  <li
                    [class.highlight]="isHighlighted(message.key, source.n)"
                    [attr.aria-current]="isHighlighted(message.key, source.n) ? 'true' : null"
                  >
                    [{{ source.n }}] {{ source.fileName }}, page {{ source.page }}
                  </li>
                }
              </ol>
            }
          }
        </li>
      }
    </ol>
  `,
})
export class MessageListComponent {
  readonly messages = input.required<readonly MessageView[]>();
  readonly busy = input(false);

  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly selected = signal<{ key: string; n: number } | null>(null);
  private stuckToBottom = true;

  protected readonly announcement = computed(() => {
    const last = this.messages().at(-1);
    if (this.busy()) {
      return 'DocuMind is answering.';
    }

    return last?.role === 'assistant' && last.state === 'complete' ? 'The answer is ready.' : '';
  });

  constructor() {
    // Keep the newest text in view while it streams, unless the reader has scrolled up to read something.
    effect(() => {
      this.messages();
      queueMicrotask(() => {
        if (this.stuckToBottom) {
          const element = this.host.nativeElement;
          element.scrollTop = element.scrollHeight;
        }
      });
    });
  }

  protected onScroll(): void {
    const element = this.host.nativeElement;
    this.stuckToBottom = element.scrollHeight - element.scrollTop - element.clientHeight < 48;
  }

  protected numbers(message: MessageView): readonly number[] {
    return message.citations.map((c) => c.n);
  }

  protected highlight(key: string, n: number): void {
    this.selected.set({ key, n });
  }

  protected isHighlighted(key: string, n: number): boolean {
    const current = this.selected();
    return current !== null && current.key === key && current.n === n;
  }
}
