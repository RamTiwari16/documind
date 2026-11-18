import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { MatButton, MatIconButton } from '@angular/material/button';
import { RouterLink } from '@angular/router';
import type { ChatSummary } from '../../../shared/api/models';
import { IconComponent } from '../../../shared/ui/icon.component';

/** My conversations, newest activity first as the server sent them. Titles come from what people typed: shown as text only. */
@Component({
  selector: 'app-chat-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, RouterLink, MatButton, MatIconButton, IconComponent],
  styles: `
    ul {
      list-style: none;
      margin: 0.5rem 0 0;
      padding: 0;
      display: grid;
      gap: 0.25rem;
    }
    li {
      display: grid;
      grid-template-columns: 1fr auto;
      align-items: center;
      border-radius: 0.5rem;
    }
    li.active {
      background: var(--mat-sys-secondary-container);
    }
    a.title {
      display: block;
      padding: 0.5rem 0.75rem;
      color: inherit;
      text-decoration: none;
      overflow-wrap: anywhere;
    }
    .when {
      display: block;
      font: var(--mat-sys-label-small);
    }
  `,
  template: `
    <a mat-flat-button routerLink="/chat"><app-icon name="add" /> New chat</a>

    @if (error(); as message) {
      <p class="error-text" role="alert">{{ message }}</p>
    }

    @if (chats().length > 0) {
      <ul aria-label="Chats">
        @for (chat of chats(); track chat.id) {
          <li [class.active]="chat.id === activeId()">
            <a
              class="title"
              [routerLink]="['/chat', chat.id]"
              [attr.aria-current]="chat.id === activeId() ? 'page' : null"
            >
              {{ chat.title }}
              <span class="when muted">{{ chat.updatedAt | date: 'medium' }}</span>
            </a>
            <button
              mat-icon-button
              type="button"
              [attr.aria-label]="'Delete the chat ' + chat.title"
              (click)="deleteRequested.emit(chat)"
            >
              <app-icon name="delete" />
            </button>
          </li>
        }
      </ul>
    } @else if (!loading() && error() === null) {
      <p class="muted">No chats yet. Ask your first question.</p>
    }
  `,
})
export class ChatListComponent {
  readonly chats = input.required<readonly ChatSummary[]>();
  readonly activeId = input<string | null>(null);
  readonly loading = input(false);
  readonly error = input<string | null>(null);

  readonly deleteRequested = output<ChatSummary>();
}
