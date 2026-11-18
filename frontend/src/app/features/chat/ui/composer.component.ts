import { ChangeDetectionStrategy, Component, computed, input, model, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButton } from '@angular/material/button';
import { MatFormField, MatLabel } from '@angular/material/form-field';
import { MatInput } from '@angular/material/input';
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
  imports: [FormsModule, MatFormField, MatLabel, MatInput, MatButton, IconComponent],
  styles: `
    form {
      display: grid;
      grid-template-columns: 1fr auto;
      gap: 0.5rem;
      align-items: start;
      margin-top: 0.5rem;
    }
    mat-form-field {
      width: 100%;
    }
    button {
      margin-top: 0.5rem;
    }
    .count {
      grid-column: 1 / -1;
      margin: 0;
      text-align: end;
    }
  `,
  template: `
    <form (submit)="submit($event)">
      <mat-form-field>
        <mat-label>Ask a question about your documents</mat-label>
        <textarea
          matInput
          name="question"
          rows="2"
          [attr.maxlength]="maxChars"
          [ngModel]="value()"
          (ngModelChange)="value.set($event)"
          (keydown)="onKeydown($event)"
        ></textarea>
      </mat-form-field>
      @if (busy()) {
        <button
          mat-flat-button
          type="button"
          aria-label="Stop generating the answer"
          (click)="stop.emit()"
        >
          <app-icon name="stop" /> Stop
        </button>
      } @else {
        <button mat-flat-button type="submit" [disabled]="empty()" aria-label="Send the question">
          <app-icon name="send" /> Send
        </button>
      }
      @if (value().length > nearLimit) {
        <p class="count muted" aria-live="polite">{{ value().length }} / {{ maxChars }}</p>
      }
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
