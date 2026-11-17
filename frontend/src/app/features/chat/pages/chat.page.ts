import {
  ChangeDetectionStrategy,
  Component,
  effect,
  inject,
  input,
  signal,
  untracked,
} from '@angular/core';
import { MatDialog } from '@angular/material/dialog';
import { MatProgressBar } from '@angular/material/progress-bar';
import { Router } from '@angular/router';
import type { ChatSummary } from '../../../shared/api/models';
import { confirm } from '../../../shared/ui/confirm-dialog.component';
import { EmptyStateComponent } from '../../../shared/ui/empty-state.component';
import { ChatStore } from '../data-access/chat.store';
import { ChatListComponent } from '../ui/chat-list.component';
import { ComposerComponent } from '../ui/composer.component';
import { MessageListComponent } from '../ui/message-list.component';

/**
 * The chat screen: my chats on one side, the conversation and the question box on the other. The open chat's id arrives from the route
 * (`/chat` is a new chat, `/chat/:id` an existing one). The state lives in `ChatStore`, which the chat routes provide, so a running answer
 * keeps streaming when a new chat gets its address and this page is created again.
 */
@Component({
  selector: 'app-chat-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    MatProgressBar,
    EmptyStateComponent,
    ChatListComponent,
    MessageListComponent,
    ComposerComponent,
  ],
  styles: `
    .layout {
      display: grid;
      grid-template-columns: 16rem 1fr;
      gap: 1rem;
    }
    @media (max-width: 48rem) {
      .layout {
        grid-template-columns: 1fr;
      }
    }
  `,
  template: `
    <div class="page layout">
      <aside aria-label="Your chats">
        <app-chat-list
          [chats]="store.chats()"
          [activeId]="store.chatId()"
          [loading]="store.chatsLoading()"
          [error]="store.chatsError()"
          (deleteRequested)="askToDelete($event)"
        />
      </aside>

      <section aria-label="Conversation">
        @if (store.messagesLoading()) {
          <mat-progress-bar mode="indeterminate" aria-label="Loading the conversation" />
        }
        @if (store.messagesError(); as message) {
          <p class="error-text" role="alert">{{ message }}</p>
        }

        @if (store.messages().length > 0) {
          <app-message-list [messages]="store.messages()" [busy]="store.busy()" />
        } @else if (!store.messagesLoading() && store.messagesError() === null) {
          <app-empty-state
            title="Ask about your documents"
            hint="Answers come only from the folders you can read, and each one shows the document and page it came from."
          />
        }

        @if (store.sendError(); as message) {
          <p class="error-text" role="alert">{{ message }}</p>
        }

        <app-composer
          [(value)]="draft"
          [busy]="store.busy()"
          (send)="send()"
          (stop)="store.stop()"
        />
      </section>
    </div>
  `,
})
export class ChatPage {
  /** From the route: absent for a new chat. */
  readonly id = input<string>();

  protected readonly store = inject(ChatStore);
  protected readonly draft = signal('');
  private readonly router = inject(Router);
  private readonly dialog = inject(MatDialog);

  constructor() {
    this.store.loadChats();

    // Show the conversation the address names. A chat the store itself just created is already the open one, so nothing is re-read.
    effect(() => {
      const id = this.id() ?? null;
      untracked(() => this.store.open(id));
    });

    // A question that could not be sent goes back into the box rather than being lost.
    effect(() => {
      const unsent = this.store.unsentQuestion();
      if (unsent !== null) {
        this.draft.set(unsent);
        untracked(() => this.store.acknowledgeUnsent());
      }
    });
  }

  protected send(): void {
    const question = this.draft();
    if (this.store.busy() || question.trim().length === 0) {
      return;
    }

    this.draft.set('');
    this.store.send(
      question,
      (chatId) => void this.router.navigate(['/chat', chatId], { replaceUrl: true }),
    );
  }

  protected askToDelete(chat: ChatSummary): void {
    confirm(this.dialog, {
      title: 'Delete this chat?',
      message: `“${chat.title}” and its messages will be removed.`,
      confirmLabel: 'Delete',
    }).subscribe((confirmed) => {
      if (!confirmed) {
        return;
      }

      const wasOpen = this.store.chatId() === chat.id;
      this.store.deleteChat(chat.id);
      if (wasOpen) {
        void this.router.navigate(['/chat']);
      }
    });
  }
}
