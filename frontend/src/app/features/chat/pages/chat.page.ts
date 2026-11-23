import {
  ChangeDetectionStrategy,
  Component,
  ElementRef,
  Injector,
  afterNextRender,
  computed,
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
import { IconComponent } from '../../../shared/ui/icon.component';
import { ChatLayout } from '../data-access/chat-layout';
import { ChatStore } from '../data-access/chat.store';
import { ChatListComponent } from '../ui/chat-list.component';
import { ComposerComponent } from '../ui/composer.component';
import { MessageListComponent } from '../ui/message-list.component';

/**
 * The chat screen, laid out like the Agent Console template: my chats in a column on the left (a drawer on a narrow screen), and beside it
 * a slim header, the conversation and the question box. The open chat's id arrives from the route (`/chat` is a new chat, `/chat/:id` an
 * existing one). The state lives in `ChatStore`, which the chat routes provide, so a running answer keeps streaming when a new chat gets
 * its address and this page is created again.
 */
@Component({
  selector: 'app-chat-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    MatProgressBar,
    IconComponent,
    ChatListComponent,
    MessageListComponent,
    ComposerComponent,
  ],
  host: { '(keydown.escape)': 'closeDrawer()' },
  styles: `
    :host {
      display: block;
    }
    .console {
      position: relative;
      box-sizing: border-box;
      display: grid;
      grid-template-columns: 0 minmax(0, 1fr);
      padding: 0.75rem;
      /* One row exactly as tall as the console. An implicit auto row grows to its tallest child, so a long list of chats pushed the question box out of the window. */
      grid-template-rows: minmax(0, 1fr);
      height: calc(100dvh - var(--dm-bar-height));
      min-height: 28rem;
      /* clip, not hidden: the drawer slides in from outside this box, and focusing it must not make the browser scroll the box. */
      overflow: clip;
      transition:
        grid-template-columns 0.35s var(--dm-ease),
        column-gap 0.35s var(--dm-ease);
    }
    .console.open {
      grid-template-columns: 16rem minmax(0, 1fr);
      column-gap: 0.75rem;
    }
    .side {
      min-width: 0;
      /* A grid item that is clipped (unlike one that scrolls) is not allowed to be smaller than its content unless told so. */
      min-height: 0;
      overflow: clip;
      /* A card with a visible edge. Closed, it is 0 wide and has no background, so its transparent border leaves no sliver. */
      border: 1px solid transparent;
      border-radius: 1rem;
      transition:
        border-color 0.35s ease,
        background-color 0.35s ease;
    }
    .console.open .side {
      border-color: var(--dm-edge);
      background: var(--dm-raised);
      box-shadow:
        0 1px 2px rgb(0 0 0 / 0.07),
        0 12px 28px -16px rgb(0 0 0 / 0.38);
    }
    .side-in {
      position: relative;
      width: 15.75rem;
      height: 100%;
    }
    .close {
      display: none;
    }
    .side {
      grid-column: 1;
    }
    .main {
      /* Explicit: on a narrow screen the list is a drawer taken out of the grid, and this must not move into its zero-width column. */
      grid-column: 2;
      display: flex;
      flex-direction: column;
      min-width: 0;
      min-height: 0;
      /* The conversation is a card too: a visible edge, a lifted shadow and its own background. */
      border: 1px solid var(--dm-edge);
      border-radius: 1rem;
      background: var(--dm-raised);
      box-shadow:
        0 1px 2px rgb(0 0 0 / 0.07),
        0 12px 28px -16px rgb(0 0 0 / 0.38);
      overflow: clip;
    }
    .bar {
      flex: none;
      display: flex;
      align-items: center;
      gap: 0.625rem;
      min-height: 3rem;
      padding: 0 0.75rem;
      border-bottom: 1px solid var(--dm-edge);
      background: color-mix(in srgb, var(--dm-sunk) 38%, var(--dm-raised));
    }
    .toggle {
      display: grid;
      place-items: center;
      width: 2rem;
      height: 2rem;
      border: 1px solid var(--dm-edge);
      border-radius: 0.625rem;
      background: var(--dm-raised);
      color: var(--dm-ink);
      font-size: 1.1rem;
      cursor: pointer;
      transition: background-color 0.2s ease;
    }
    .toggle:hover,
    .toggle[aria-expanded='true'] {
      background: var(--dm-sunk);
    }
    .title {
      min-width: 0;
      margin: 0;
      overflow: hidden;
      font-size: 0.9375rem;
      font-weight: 700;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .status {
      display: flex;
      align-items: center;
      gap: 0.5rem;
      margin-left: auto;
      padding: 0.25rem 0.7rem;
      border: 1px solid var(--dm-edge);
      border-radius: 999px;
      background: var(--dm-raised);
      font-family: var(--dm-mono);
      font-size: 0.75rem;
      font-weight: 700;
      white-space: nowrap;
    }
    .spin {
      width: 0.7rem;
      height: 0.7rem;
      border: 1.6px solid currentColor;
      border-right-color: transparent;
      border-radius: 50%;
      animation: spin 0.9s linear infinite;
    }
    @keyframes spin {
      to {
        transform: rotate(360deg);
      }
    }
    .stage {
      position: relative;
      flex: 1;
      min-height: 0;
    }
    .stage mat-progress-bar {
      position: absolute;
      inset: 0 0 auto;
      z-index: 1;
    }
    .notice {
      flex: none;
      margin: 0;
      padding: 0.5rem clamp(1.1rem, 5%, 2.75rem);
      font-size: 0.8125rem;
    }
    .welcome {
      box-sizing: border-box;
      height: 100%;
      overflow-y: auto;
      padding: 2.25rem clamp(1.1rem, 5%, 2.75rem);
    }
    .welcome > * {
      max-width: 48.75rem;
      margin-inline: auto;
    }
    .welcome > .mark {
      /* Aligned with the headline below it: the left edge of the centred column (the rule above puts it in the middle). */
      margin-left: calc((100% - min(100%, 48.75rem)) / 2);
      margin-right: auto;
      display: grid;
      place-items: center;
      width: 3rem;
      height: 3rem;
      margin-bottom: 1rem;
      border: 1px solid var(--dm-edge);
      border-radius: 50%;
      background: var(--dm-surface);
      box-shadow:
        0 1px 2px rgb(0 0 0 / 0.07),
        0 6px 14px -8px rgb(0 0 0 / 0.3);
    }
    .mark svg {
      width: 1.7rem;
      height: 1.7rem;
    }
    .welcome h2 {
      margin-block: 0 0.75rem;
      font-size: 2.125rem;
      font-weight: 700;
      line-height: 1.1;
      letter-spacing: -0.028em;
    }
    .lead {
      max-width: 34rem;
      margin-block: 0;
      line-height: 1.6;
    }
    .tips {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(10.5rem, 1fr));
      gap: 0.625rem;
      margin-top: 1.6rem;
    }
    .tip {
      padding: 0.9rem 1rem 1rem;
      border: 1px solid var(--dm-edge);
      border-radius: 0.875rem;
      background: var(--dm-surface);
      box-shadow:
        0 1px 2px rgb(0 0 0 / 0.07),
        0 6px 14px -8px rgb(0 0 0 / 0.3);
      font-size: 0.78rem;
      line-height: 1.5;
      color: var(--dm-muted);
      transition:
        transform 0.3s var(--dm-ease),
        box-shadow 0.3s var(--dm-ease);
    }
    .tip:hover {
      transform: translateY(-2px);
      box-shadow:
        0 1px 2px rgb(0 0 0 / 0.07),
        0 12px 28px -16px rgb(0 0 0 / 0.38);
    }
    .memory-tip {
      margin-block: 1rem 0;
      font-size: 0.78rem;
      line-height: 1.5;
    }
    .tip .num {
      display: block;
      margin-bottom: 0.5rem;
    }
    .tip b {
      display: block;
      margin-bottom: 0.2rem;
      font-size: 0.78rem;
      color: var(--dm-ink);
    }
    .scrim {
      display: none;
    }
    @media (max-width: 45rem) {
      .console,
      .console.open {
        grid-template-columns: 0 minmax(0, 1fr);
        column-gap: 0;
        padding: 0.5rem;
      }
      .side {
        position: absolute;
        inset: 0 auto 0 0;
        z-index: 6;
        width: min(18rem, 86vw);
        border-color: var(--dm-edge);
        border-radius: 0 1rem 1rem 0;
        background: var(--dm-raised);
        transform: translateX(-100%);
        visibility: hidden;
        transition:
          transform 0.3s var(--dm-ease),
          visibility 0s 0.3s;
      }
      .console.open .side {
        transform: none;
        visibility: visible;
        box-shadow: 0 0 2.5rem rgb(0 0 0 / 0.35);
        transition: transform 0.3s var(--dm-ease);
      }
      .side-in {
        width: 100%;
      }
      .close {
        position: absolute;
        top: 0.6rem;
        right: 0.6rem;
        z-index: 1;
        display: grid;
        place-items: center;
        width: 2.25rem;
        height: 2.25rem;
        border: 0;
        border-radius: 8px;
        background: none;
        color: var(--dm-ink);
        font-size: 1.1rem;
        cursor: pointer;
      }
      .close:hover {
        background: var(--dm-rule);
      }
      .console.open .scrim {
        display: block;
        position: absolute;
        inset: 0;
        z-index: 5;
        border: 0;
        background: rgb(0 0 0 / 0.3);
      }
    }
  `,
  template: `
    <div class="console" [class.open]="layout.listOpen()">
      <aside
        id="chat-sidebar"
        class="side"
        aria-label="Your chats"
        [attr.inert]="layout.listOpen() ? null : ''"
      >
        <div class="side-in">
          <button
            class="close"
            type="button"
            aria-label="Close the list of chats"
            (click)="closeDrawer()"
          >
            <app-icon name="close" />
          </button>
          <app-chat-list
            [chats]="store.chats()"
            [activeId]="store.chatId()"
            [loading]="store.chatsLoading()"
            [error]="store.chatsError()"
            (deleteRequested)="askToDelete($event)"
            (navigated)="closeDrawer()"
          />
        </div>
      </aside>
      <!-- Only for a tap: the Close button inside the list is what a keyboard or a screen reader uses. -->
      <button
        class="scrim"
        type="button"
        tabindex="-1"
        aria-hidden="true"
        (click)="closeDrawer()"
      ></button>

      <section
        class="main"
        aria-label="Conversation"
        [attr.inert]="layout.drawerOpen() ? '' : null"
      >
        <div class="bar">
          <button
            #toggleButton
            class="toggle"
            type="button"
            aria-label="Show or hide your chats"
            aria-controls="chat-sidebar"
            [attr.aria-expanded]="layout.listOpen()"
            (click)="toggleSidebar()"
          >
            <app-icon name="menu" />
          </button>
          <h1 class="title">{{ title() }}</h1>
          @if (store.busy()) {
            <span class="status" aria-hidden="true"><span class="spin"></span> Answering…</span>
          }
        </div>

        <div class="stage">
          @if (store.messagesLoading()) {
            <mat-progress-bar mode="indeterminate" aria-label="Loading the conversation" />
          }

          @if (store.messages().length > 0) {
            <app-message-list [messages]="store.messages()" [busy]="store.busy()" />
          } @else if (!store.messagesLoading() && store.messagesError() === null) {
            <div class="welcome">
              <div class="mark" aria-hidden="true">
                <svg viewBox="0 0 24 24" focusable="false">
                  <circle
                    cx="12"
                    cy="12"
                    r="8.5"
                    fill="none"
                    stroke="currentColor"
                    stroke-width="2.4"
                  />
                  <circle cx="18.2" cy="6" r="2.4" fill="currentColor" />
                </svg>
              </div>
              <h2>Ask about your documents</h2>
              <p class="lead muted">
                Answers come only from the folders you can read, and each one shows the document and
                page it came from.
              </p>
              <div class="tips">
                <div class="tip">
                  <span class="num dm-caption" aria-hidden="true">01</span>
                  <b>Only what you may read</b>
                  Questions search just the folders you have access to.
                </div>
                <div class="tip">
                  <span class="num dm-caption" aria-hidden="true">02</span>
                  <b>Every answer cites its source</b>
                  Press a [1] in an answer to see which file and page it came from.
                </div>
                <div class="tip">
                  <span class="num dm-caption" aria-hidden="true">03</span>
                  <b>Up to 2,000 characters</b>
                  Enter sends your question. Shift+Enter starts a new line.
                </div>
              </div>
              <p class="memory-tip muted">
                Want the assistant to keep something in mind? Say “Remember that I prefer short
                answers”. What it remembers is listed under Settings, where you can delete it.
              </p>
            </div>
          }
        </div>

        @if (store.messagesError(); as message) {
          <p class="notice error-text" role="alert">{{ message }}</p>
        }
        @if (store.sendError(); as message) {
          <p class="notice error-text" role="alert">{{ message }}</p>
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
  protected readonly layout = inject(ChatLayout);
  /**
   * The page's heading. For a chat that is not in the list (the list holds the 50 most recent, and arrives after the page) it is the first
   * thing that was asked, never the words "New chat", which would be wrong for a conversation that is on screen.
   */
  protected readonly title = computed(() => {
    const id = this.store.chatId();
    if (id === null) {
      return 'New chat';
    }

    const known = this.store.chats().find((c) => c.id === id)?.title;
    const firstQuestion = this.store.messages().find((m) => m.role === 'user')?.text;
    return known ?? (firstQuestion ? firstQuestion.slice(0, 60) : 'Conversation');
  });
  private readonly router = inject(Router);
  private readonly dialog = inject(MatDialog);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);

  protected toggleSidebar(): void {
    this.layout.toggle();
    if (this.layout.drawerOpen()) {
      // A drawer that opens takes the keyboard with it: the first thing in it, so Tab walks its chats and not the page behind.
      this.focusAfterRender('#chat-sidebar a');
    }
  }

  /** The drawer (narrow screens only) closes after a link is followed, on Escape, on a tap outside it and with its Close button. */
  protected closeDrawer(): void {
    if (this.layout.closeDrawer()) {
      // The element that had the keyboard is inside what just became hidden: give it back to the button that opens the drawer (on this page,
      // or on the one that replaces it when the chosen chat has its own address).
      this.layout.requestToggleFocus();
      this.focusToggleAfterRender();
    }
  }

  private focusToggleAfterRender(): void {
    afterNextRender(
      () => {
        if (this.layout.takeToggleFocus()) {
          this.host.nativeElement.querySelector<HTMLElement>('button.toggle')?.focus();
        }
      },
      { injector: this.injector },
    );
  }

  private focusAfterRender(selector: string): void {
    afterNextRender(() => this.host.nativeElement.querySelector<HTMLElement>(selector)?.focus(), {
      injector: this.injector,
    });
  }

  constructor() {
    this.focusToggleAfterRender(); // a request made by the page this one replaced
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
