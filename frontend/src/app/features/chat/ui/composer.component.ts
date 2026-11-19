import { ChangeDetectionStrategy, Component, computed, input, model, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { IconComponent } from '../../../shared/ui/icon.component';

/** The API refuses a longer question (2,000 characters); the box stops there so the user is not surprised after pressing Send. */
export const COMPOSER_MAX_CHARS = 2_000;

/**
 * Where the question is typed. Enter sends, Shift+Enter starts a new line (and Enter inside an input method's composition, as when
 * typing Hindi, only confirms the word). While an answer is arriving the Send button becomes Stop.
 */
@Component({
  selector: 'app-composer',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, IconComponent],
  styles: `
    :host {
      display: block;
      padding: 0.25rem clamp(0.75rem, 4%, 2rem) 0.75rem;
    }
    form {
      max-width: 48.75rem;
      margin: 0 auto;
    }
    .row {
      display: flex;
      align-items: flex-end;
      gap: 0.625rem;
      padding: 0.5rem 0.5rem 0.5rem 1.1rem;
      /* A box with an edge you can see: --dm-border is at least 3:1 on the page and on the panel (WCAG 1.4.11). */
      border: 1px solid var(--dm-border);
      border-radius: 1.25rem;
      background: var(--dm-surface);
      box-shadow:
        0 1px 2px rgb(0 0 0 / 0.07),
        0 6px 14px -8px rgb(0 0 0 / 0.3);
      transition:
        border-color 0.2s ease,
        box-shadow 0.2s ease;
    }
    .row:focus-within {
      border-color: var(--dm-ink);
      box-shadow: 0 0 0 3px color-mix(in srgb, var(--dm-ink) 18%, transparent);
    }
    textarea {
      flex: 1;
      min-width: 0;
      min-height: 1.6rem;
      max-height: 10rem;
      padding: 0.35rem 0;
      border: 0;
      outline: none;
      resize: none;
      background: transparent;
      color: var(--dm-ink);
      font: inherit;
      /* 16px: a smaller size makes iOS zoom the page when the box is focused. */
      font-size: 1rem;
      line-height: 1.6;
      field-sizing: content;
    }
    textarea::placeholder {
      color: var(--dm-faint);
      opacity: 1;
    }
    .go {
      flex: none;
      display: grid;
      place-items: center;
      width: 2.25rem;
      height: 2.25rem;
      border: 0;
      border-radius: 50%;
      background: var(--dm-ink);
      color: var(--dm-surface);
      font-size: 0.95rem;
      cursor: pointer;
      transition:
        opacity 0.2s ease,
        transform 0.25s var(--dm-ease);
    }
    .go:disabled {
      opacity: 0.35;
      cursor: default;
    }
    .go:not(:disabled):hover {
      transform: translateY(-2px);
    }
    .foot {
      display: flex;
      justify-content: space-between;
      gap: 1rem;
      margin: 0.5rem 0.25rem 0;
      font-family: var(--dm-mono);
      font-size: 0.6875rem;
      color: var(--dm-faint);
    }
    .count {
      margin: 0;
      white-space: nowrap;
    }
  `,
  template: `
    <form (submit)="submit($event)">
      <div class="row">
        <textarea
          name="question"
          rows="1"
          aria-label="Ask a question about your documents"
          placeholder="Ask a question about your documents"
          [attr.maxlength]="maxChars"
          [ngModel]="value()"
          (ngModelChange)="value.set($event)"
          (keydown)="onKeydown($event)"
        ></textarea>
        @if (busy()) {
          <button
            class="go"
            type="button"
            aria-label="Stop generating the answer"
            (click)="stop.emit()"
          >
            <app-icon name="stop" />
          </button>
        } @else {
          <button class="go" type="submit" [disabled]="empty()" aria-label="Send the question">
            <app-icon name="send" />
          </button>
        }
      </div>
      <p class="foot">
        <span>Enter to send · Shift+Enter for a new line</span>
        @if (value().length > nearLimit) {
          <span class="count" aria-live="polite">{{ value().length }} / {{ maxChars }}</span>
        }
      </p>
    </form>
  `,
})
export class ComposerComponent {
  /** The text of the box (two-way: `[(value)]`). */
  readonly value = model('');
  readonly busy = input(false);

  readonly send = output<void>();
  readonly stop = output<void>();

  protected readonly maxChars = COMPOSER_MAX_CHARS;
  protected readonly nearLimit = COMPOSER_MAX_CHARS - 200;
  protected readonly empty = computed(() => this.value().trim().length === 0);

  protected submit(event: Event): void {
    event.preventDefault();
    this.trySend();
  }

  protected onKeydown(event: KeyboardEvent): void {
    if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
      event.preventDefault();
      this.trySend();
    }
  }

  private trySend(): void {
    if (!this.busy() && !this.empty()) {
      this.send.emit();
    }
  }
}
