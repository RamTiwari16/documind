import {
  ChangeDetectionStrategy,
  Component,
  ElementRef,
  afterNextRender,
  effect,
  Injector,
  inject,
  untracked,
  viewChild,
} from '@angular/core';
import { MatButton } from '@angular/material/button';
import { MatDialog } from '@angular/material/dialog';
import { MatProgressBar } from '@angular/material/progress-bar';
import { AuthSession } from '../../../core/auth/auth-session';
import { confirm } from '../../../shared/ui/confirm-dialog.component';
import { EmptyStateComponent } from '../../../shared/ui/empty-state.component';
import { MemoriesStore } from '../data-access/memories.store';
import { AboutYouComponent } from '../ui/about-you.component';
import { MemoryListComponent } from '../ui/memory-list.component';

/** A memory the person agreed to delete: where it was in the list, so the keyboard focus can go to its neighbour once it is gone. */
interface PendingRemoval {
  readonly id: string;
  readonly index: number;
}

/**
 * Settings: what the assistant remembers (list and delete, nothing to add: it saves a memory when asked to in the chat) and what it knows about
 * the person. The same for every role; the server only ever returns the caller's own memories (and answers 404 for anything else).
 */
@Component({
  selector: 'app-settings-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [MemoriesStore],
  imports: [MatButton, MatProgressBar, EmptyStateComponent, MemoryListComponent, AboutYouComponent],
  styles: `
    @media (min-width: 64rem) {
      .dm-layout:has(.about) {
        grid-template-columns: minmax(0, 1fr) 22rem;
      }
    }
    .memories {
      min-height: 6rem;
    }
    .memories-head {
      display: flex;
      flex-wrap: wrap;
      align-items: baseline;
      justify-content: space-between;
      gap: 0.25rem 1rem;
      padding: 1.1rem 1.25rem 0;
    }
    .memories-head h2 {
      margin: 0;
      font-size: 1.125rem;
      font-weight: 700;
    }
    .memories-head h2:focus {
      outline: none;
    }
    .memories-head h2:focus-visible {
      outline: 2px solid var(--dm-ink);
      outline-offset: 4px;
    }
    .count {
      margin: 0;
      font-family: var(--dm-mono);
      font-size: 0.8125rem;
      font-weight: 600;
    }
    .memories > .dm-sub {
      margin: 0.25rem 1.25rem 0.75rem;
    }
    .limit {
      margin: 0 1.25rem 0.75rem;
      font-size: 0.8125rem;
      font-weight: 600;
    }
    .retry {
      margin: 0 0.75rem 0.75rem;
    }
    .about {
      align-self: start;
    }
  `,
  template: `
    <section class="page">
      <header class="dm-head">
        <div>
          <p class="dm-caption">Assistant</p>
          <h1>Settings</h1>
          <p class="dm-sub">
            What the assistant knows about you and what it has been asked to remember. Nothing here
            changes who can read which folder.
          </p>
        </div>
      </header>

      <div class="dm-layout">
        <section class="dm-card memories" aria-labelledby="memories-title">
          @if (store.status() === 'loading') {
            <mat-progress-bar mode="indeterminate" aria-label="Loading your memories" />
          }
          <div class="memories-head">
            <h2 id="memories-title" #title tabindex="-1">What the assistant remembers</h2>
            @if (store.status() === 'ready') {
              <p class="count">{{ store.count() }} of {{ store.limit() }}</p>
            }
          </div>
          <p class="dm-sub">
            Say “remember that …” in the chat and it is kept here. Delete one and the assistant
            forgets it from the next question on.
          </p>

          @if (store.error(); as message) {
            <p class="dm-notice" role="alert">{{ message }}</p>
          }
          @if (store.status() === 'error') {
            <button class="retry" mat-stroked-button type="button" (click)="store.load()">
              Try again
            </button>
          }

          @if (store.count() > 0) {
            @if (store.count() >= store.limit()) {
              <p class="limit" role="status">
                That is the most it can keep. Delete one to make room for a new memory.
              </p>
            }
            <app-memory-list
              [memories]="store.memories()"
              [removingId]="store.removingId()"
              (remove)="askToRemove($event)"
            />
          } @else if (store.status() === 'ready') {
            <app-empty-state
              title="Nothing remembered yet"
              hint="In the chat, say “Remember that I prefer short answers” and the assistant will keep it here."
            />
          }
        </section>

        @if (session.user(); as user) {
          <section class="dm-card dm-pad about" aria-labelledby="about-title">
            <h2 id="about-title">What the assistant knows about you</h2>
            <p class="dm-sub">
              This is sent with each question so answers fit you. Your e-mail address is not.
            </p>
            <app-about-you
              [name]="user.displayName"
              [role]="user.role"
              [department]="user.department"
              [language]="user.language"
            />
          </section>
        }
      </div>
    </section>
  `,
})
export class SettingsPage {
  protected readonly store = inject(MemoriesStore);
  protected readonly session = inject(AuthSession);
  private readonly dialog = inject(MatDialog);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly title = viewChild.required<ElementRef<HTMLElement>>('title');
  private pending: PendingRemoval | null = null;

  constructor() {
    this.store.load();

    // When the memory the person deleted has left the list, its button is gone and the focus with it: move it to the next row's button,
    // the one before, or (the list is empty) the heading of the card, so a keyboard user is never left on nothing.
    effect(() => {
      const memories = this.store.memories();
      const pending = this.pending;
      if (pending === null || memories.some((memory) => memory.id === pending.id)) {
        return;
      }

      this.pending = null;
      const target = Math.min(pending.index, memories.length - 1);
      untracked(() =>
        afterNextRender({ write: () => this.focusRow(target) }, { injector: this.injector }),
      );
    });
  }

  /** Deleting forgets the memory for good, so it is confirmed first, with the memory's own words (shown as text) in the question. */
  protected askToRemove(id: string): void {
    const index = this.store.memories().findIndex((memory) => memory.id === id);
    const memory = this.store.memories()[index];
    if (memory === undefined) {
      return;
    }

    confirm(this.dialog, {
      title: 'Delete this memory?',
      message: `The assistant will forget “${memory.text}”. This cannot be undone.`,
      confirmLabel: 'Delete',
    }).subscribe((confirmed) => {
      if (confirmed) {
        this.pending = { id, index };
        this.store.remove(id);
      }
    });
  }

  private focusRow(index: number): void {
    const buttons = this.host.nativeElement.querySelectorAll<HTMLButtonElement>(
      'app-memory-list li button',
    );
    const button = index >= 0 ? buttons[index] : undefined;
    (button ?? this.title().nativeElement).focus();
  }
}
