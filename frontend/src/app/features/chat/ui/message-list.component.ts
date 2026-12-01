import {
  ChangeDetectionStrategy,
  Component,
  ElementRef,
  computed,
  effect,
  inject,
  input,
} from '@angular/core';
import type { AiCitation } from '../../../shared/api/models';
import { MarkdownViewComponent } from '../../../shared/markdown/markdown-view.component';
import { ThinkingOrbComponent } from '../../../shared/ui/thinking-orb.component';
import { type SourceGroup, groupSources, pagesLabel } from './sources';

/** What the list needs of a message; the chat store's messages have this shape. */
export interface MessageView {
  readonly key: string;
  readonly role: 'user' | 'assistant';
  readonly text: string;
  readonly citations: readonly AiCitation[];
  readonly state: 'complete' | 'streaming' | 'stopped';
  /** A fixed-words status for a tool the answer is waiting on (M6). Never server text: the store maps the tool event to it. */
  readonly toolStatus?: {
    readonly label: string;
    readonly outcome: 'running' | 'done' | 'failed';
  } | null;
}

/**
 * The conversation. A person's own text is shown as text. The assistant's markdown goes through the safe renderer (A9): nothing here
 * assigns HTML. The `[n]` markers are not shown: the sources the server sent are listed under the answer, numbered 1, 2, 3 in the order the
 * answer uses them, with the pages of one file together.
 */
@Component({
  selector: 'app-message-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MarkdownViewComponent, ThinkingOrbComponent],
  host: { '(scroll)': 'onScroll()' },
  styles: `
    :host {
      display: block;
      box-sizing: border-box;
      height: 100%;
      overflow-y: auto;
      padding: 1.25rem clamp(0.9rem, 4%, 2rem) 1.5rem;
      scrollbar-width: thin;
      scrollbar-color: var(--dm-rule) transparent;
    }
    ol {
      list-style: none;
      max-width: 48.75rem;
      margin: 0 auto;
      padding: 0;
    }
    .message {
      min-width: 0;
    }
    /* The person's question is a dark bubble on the right; each answer is a card with an edge you can see, on the left. */
    .user {
      display: flex;
      flex-direction: column;
      align-items: flex-end;
    }
    .user:not(:first-child) {
      margin-top: 1.9rem;
    }
    .who {
      display: block;
    }
    .user .who {
      margin-right: 0.35rem;
    }
    .ask {
      max-width: min(100%, 36rem);
      margin: 0.3rem 0 0;
      padding: 0.7rem 1.05rem;
      border-radius: 1.15rem 1.15rem 0.3rem 1.15rem;
      background: var(--dm-ink);
      box-shadow: 0 6px 14px -8px rgb(0 0 0 / 0.45);
      color: var(--dm-surface);
      font-size: 0.9375rem;
      font-weight: 500;
      line-height: 1.5;
      white-space: pre-wrap;
      overflow-wrap: anywhere;
    }
    .assistant {
      margin-top: 0.9rem;
      padding: 0.85rem 1.1rem 1rem;
      border: 1px solid var(--dm-edge);
      border-radius: 0.3rem 1.15rem 1.15rem 1.15rem;
      background: var(--dm-surface);
      box-shadow:
        0 1px 2px rgb(0 0 0 / 0.07),
        0 6px 14px -8px rgb(0 0 0 / 0.3);
      font-size: 0.9375rem;
      line-height: 1.62;
    }
    .assistant .who {
      margin-bottom: 0.5rem;
    }
    .assistant .who::before {
      content: '';
      display: inline-block;
      width: 0.6rem;
      height: 0.6rem;
      margin-right: 0.45rem;
      border: 2px solid currentColor;
      border-radius: 50%;
      vertical-align: -1px;
    }
    .thinking {
      display: flex;
      align-items: center;
      gap: 0.75rem;
      margin-top: 0.25rem;
    }
    .thinking .orb {
      flex: none;
      width: 4.5rem;
    }
    .status {
      min-width: 0;
      overflow-wrap: anywhere;
    }
    .tool-status[data-outcome='failed'] {
      color: var(--dm-ink);
    }
    .note {
      margin: 0.75rem 0 0;
      font-size: 0.8125rem;
    }
    .sources-block {
      margin: 1rem 0 0;
      padding: 0.7rem 0 0;
      border-top: 1px dashed var(--dm-edge);
    }
    .sources {
      display: flex;
      flex-wrap: wrap;
      gap: 0.5rem;
      margin: 0.4rem 0 0;
      padding: 0;
      list-style: none;
    }
    .sources li {
      display: flex;
      align-items: baseline;
      gap: 0.45rem;
      padding: 0.3rem 0.65rem 0.3rem 0.45rem;
      border-radius: 0.5rem;
      background: var(--dm-raised);
      box-shadow: inset 0 0 0 1px var(--dm-edge);
      color: var(--dm-muted);
      font-family: var(--dm-mono);
      font-size: 0.6875rem;
      overflow-wrap: anywhere;
    }
    .sources .no {
      flex: none;
      min-width: 1.1rem;
      padding: 0 0.25rem;
      border-radius: 0.25rem;
      background: var(--dm-sunk);
      color: var(--dm-ink);
      font-weight: 700;
      text-align: center;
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
            <span class="who dm-caption">You</span>
            <p class="ask">{{ message.text }}</p>
          } @else {
            <span class="who dm-caption">DocuMind</span>
            <app-markdown
              [text]="message.text"
              [citations]="numbers(message)"
              [unfinished]="message.state !== 'complete'"
            />
            @if (message.state === 'streaming' && message.text === '') {
              <div class="thinking">
                <div class="orb"><app-thinking-orb [active]="true" /></div>
                <span class="status muted" aria-live="polite">
                  @if (message.toolStatus; as tool) {
                    <span class="tool-status" [attr.data-outcome]="tool.outcome">{{
                      tool.label
                    }}</span>
                  } @else {
                    Thinking…
                  }
                </span>
              </div>
            }
            @if (message.state === 'stopped') {
              <p class="note muted">Stopped. This partial answer was not saved.</p>
            }
            @if (sourcesOf(message); as sources) {
              @if (sources.length > 0) {
                <div class="sources-block">
                  <span class="dm-caption" aria-hidden="true">Sources</span>
                  <ol class="sources" aria-label="Sources">
                    @for (source of sources; track source.documentId; let position = $index) {
                      <li>
                        <span class="no" aria-hidden="true">{{ position + 1 }}</span
                        >{{ ' ' }}<span>{{ source.fileName }}, {{ label(source.pages) }}</span>
                      </li>
                    }
                  </ol>
                </div>
              }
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
  private readonly sourceCache = new WeakMap<MessageView, readonly SourceGroup[]>();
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

  /**
   * The list under an answer, worked out once per message object (a streamed token makes a new object for the answer that is arriving
   * only, so the finished answers above it are not worked out again on every token).
   */
  protected sourcesOf(message: MessageView): readonly SourceGroup[] {
    let groups = this.sourceCache.get(message);
    if (groups === undefined) {
      groups = groupSources(message.text, message.citations);
      this.sourceCache.set(message, groups);
    }

    return groups;
  }

  protected readonly label = pagesLabel;
}
