import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { RouterLink } from '@angular/router';
import type { ChatSummary } from '../../../shared/api/models';
import { IconComponent } from '../../../shared/ui/icon.component';

/** My conversations, newest activity first as the server sent them. Titles come from what people typed: shown as text only. */
@Component({
  selector: 'app-chat-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, RouterLink, IconComponent],
  styles: `
    :host {
      display: flex;
      flex-direction: column;
      min-height: 0;
      height: 100%;
    }
    .new {
      display: flex;
      align-items: center;
      justify-content: center;
      gap: 0.5rem;
      height: 2.125rem;
      margin: 0.75rem 0.75rem 0.5rem;
      border-radius: 999px;
      box-shadow: 0 6px 14px -8px rgb(0 0 0 / 0.45);
      background: var(--dm-ink);
      color: var(--dm-surface);
      font-family: var(--dm-mono);
      font-size: 0.6875rem;
      font-weight: 700;
      letter-spacing: 0.08em;
      text-decoration: none;
      text-transform: uppercase;
      transition: transform 0.25s var(--dm-ease);
    }
    .new:hover {
      transform: translateY(-1px);
    }
    .heading {
      margin: 0.75rem 1.25rem 0.25rem;
    }
    ul {
      flex: 1;
      min-height: 0;
      margin: 0;
      padding: 0 0.5rem 0.5rem;
      list-style: none;
      overflow-y: auto;
      scrollbar-width: thin;
      scrollbar-color: var(--dm-rule) transparent;
    }
    li {
      position: relative;
      display: grid;
      grid-template-columns: minmax(0, 1fr) auto;
      align-items: start;
      margin-bottom: 0.125rem;
      border: 1px solid transparent;
      border-radius: 0.75rem;
      transition:
        background-color 0.2s ease,
        border-color 0.2s ease;
    }
    li:hover {
      background: color-mix(in srgb, var(--dm-ink) 6%, transparent);
    }
    li.active {
      border-color: var(--dm-edge);
      background: var(--dm-sunk);
    }
    a.title {
      display: block;
      min-width: 0;
      padding: 0.55rem 0.25rem 0.6rem 0.8rem;
      color: var(--dm-ink);
      text-decoration: none;
    }
    .t {
      display: block;
      overflow: hidden;
      font-size: 0.78rem;
      font-weight: 600;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    li.active .t {
      font-weight: 700;
    }
    .when {
      display: block;
      margin-top: 0.2rem;
      font-family: var(--dm-mono);
      font-size: 0.6875rem;
      color: var(--dm-faint);
    }
    button.delete {
      display: grid;
      place-items: center;
      width: 1.75rem;
      height: 1.75rem;
      margin: 0.4rem 0.5rem 0 0;
      border: 0;
      border-radius: 6px;
      background: none;
      color: var(--dm-faint);
      font-size: 0.85rem;
      cursor: pointer;
      opacity: 0;
      transition:
        opacity 0.2s ease,
        background-color 0.2s ease;
    }
    li:hover button.delete,
    li:focus-within button.delete,
    li.active button.delete {
      opacity: 1;
    }
    @media (hover: none) {
      button.delete {
        opacity: 1;
      }
    }
    button.delete:hover {
      background: var(--dm-rule);
      color: var(--dm-ink);
    }
    p {
      margin: 0.5rem 1.25rem;
      font-size: 0.78rem;
    }
  `,
  template: `
    <a class="new" routerLink="/chat" (click)="navigated.emit()">
      <app-icon name="add" /> New chat
    </a>

    @if (error(); as message) {
      <p class="error-text" role="alert">{{ message }}</p>
    }

    @if (chats().length > 0) {
      <span class="heading dm-caption" aria-hidden="true">Recent</span>
      <ul aria-label="Chats">
        @for (chat of chats(); track chat.id) {
          <li [class.active]="chat.id === activeId()">
            <a
              class="title"
              [routerLink]="['/chat', chat.id]"
              [attr.aria-current]="chat.id === activeId() ? 'page' : null"
              [attr.title]="chat.title"
              (click)="navigated.emit()"
            >
              <span class="t">{{ chat.title }}</span>
              <span class="when">{{ chat.updatedAt | date: pattern(chat.updatedAt) }}</span>
            </a>
            <button
              class="delete"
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

  /** The time of day for something this year, the year for anything older (the day alone would be ambiguous). */
  protected pattern(iso: string): string {
    return new Date(iso).getFullYear() === new Date().getFullYear() ? 'MMM d, h:mm a' : 'MMM d, y';
  }
  /** A link was followed (the page closes the drawer on a narrow screen). */
  readonly navigated = output<void>();
}
