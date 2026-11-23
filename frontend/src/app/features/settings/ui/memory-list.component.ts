import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { MatButton } from '@angular/material/button';
import type { MemoryItem } from '../../../shared/api/models';
import { IconComponent } from '../../../shared/ui/icon.component';

/**
 * What the assistant remembers, one row each, oldest first (the order the server sends). A memory is what the person typed into the chat, so
 * it is interpolated as text (Angular escapes it) and never as HTML. The only action is Delete; its name says which memory it deletes.
 * The component asks nothing of the server: it emits the id and the page decides.
 */
@Component({
  selector: 'app-memory-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, MatButton, IconComponent],
  styles: `
    ul {
      list-style: none;
      margin: 0;
      padding: 0;
    }
    li {
      display: grid;
      grid-template-columns: minmax(0, 1fr) auto;
      gap: 0.5rem 1rem;
      align-items: center;
      padding: 0.8rem 1.25rem;
      border-top: 1px solid var(--dm-edge);
      animation: dm-row-in 0.3s var(--dm-ease) backwards;
      animation-delay: calc(var(--i, 0) * 40ms);
    }
    li:first-child {
      border-top: 0;
    }
    .text {
      min-width: 0;
      margin: 0;
      font-size: 0.9375rem;
      line-height: 1.5;
      /* A memory may be 200 characters with no space in it: it wraps instead of pushing the button off the screen. */
      overflow-wrap: anywhere;
      white-space: pre-wrap;
    }
    time {
      display: block;
      margin-top: 0.15rem;
      font-size: 0.75rem;
    }
  `,
  template: `
    <ul aria-label="What the assistant remembers">
      @for (memory of memories(); track memory.id; let i = $index) {
        <li [style.--i]="i < 10 ? i : 10">
          <div>
            <p class="text">{{ memory.text }}</p>
            <time class="dm-muted" [attr.datetime]="memory.createdAt">
              Saved {{ memory.createdAt | date: 'mediumDate' }}
            </time>
          </div>
          <button
            mat-button
            type="button"
            [disabled]="removingId() !== null"
            [attr.aria-label]="'Delete ' + memory.text"
            (click)="remove.emit(memory.id)"
          >
            <app-icon name="delete" /> Delete
          </button>
        </li>
      }
    </ul>
  `,
})
export class MemoryListComponent {
  readonly memories = input.required<readonly MemoryItem[]>();
  /** The memory whose delete is on its way. While it is, the other buttons wait too: one delete at a time. */
  readonly removingId = input<string | null>(null);

  readonly remove = output<string>();
}
