import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';

/** Below this width the list of chats is a drawer over the conversation instead of a column beside it. */
export const NARROW_QUERY = '(max-width: 45rem)';

const isNarrow = (): boolean =>
  typeof matchMedia === 'function' && matchMedia(NARROW_QUERY).matches;

/**
 * Whether the list of chats is showing, and whether the window is narrow enough for it to be a drawer. It is provided by the chat area
 * (not by the page): `/chat` and `/chat/:id` are two routes, so the page is created again when a new chat gets its address, and a person who
 * hid the list must not find it back after asking a question.
 */
@Injectable()
export class ChatLayout {
  /** The window is narrow: the list is a drawer. */
  readonly narrow = signal(isNarrow());
  /** The list is showing: a column on a wide screen (open by default), a drawer on a narrow one (closed by default). */
  readonly listOpen = signal(!this.narrow());
  /** An open drawer covers the page: nothing behind it can be reached. */
  readonly drawerOpen = computed(() => this.narrow() && this.listOpen());

  constructor() {
    // Crossing the breakpoint (a window resized, a phone turned) puts the list back where it belongs: beside the conversation on a wide
    // screen, out of the way on a narrow one. Without this a drawer left open at the wide size would cover the whole page.
    if (typeof matchMedia === 'function') {
      const query = matchMedia(NARROW_QUERY);
      const onChange = (event: MediaQueryListEvent): void => {
        this.narrow.set(event.matches);
        this.listOpen.set(!event.matches);
      };
      query.addEventListener('change', onChange);
      inject(DestroyRef).onDestroy(() => query.removeEventListener('change', onChange));
    }
  }

  private toggleFocusPending = false;

  toggle(): void {
    this.listOpen.update((open) => !open);
  }

  /**
   * A closing drawer gives the keyboard back to the button that opens it. Choosing a chat (or "New chat") can make the page anew, so the request
   * is kept here, where the new page finds it, and not in the old page, which is gone before it can honour it.
   */
  requestToggleFocus(): void {
    this.toggleFocusPending = true;
  }

  /** True once per request. */
  takeToggleFocus(): boolean {
    const pending = this.toggleFocusPending;
    this.toggleFocusPending = false;
    return pending;
  }

  /** Closes the drawer (and only the drawer: a column on a wide screen stays). Returns whether it was open. */
  closeDrawer(): boolean {
    if (!this.drawerOpen()) {
      return false;
    }

    this.listOpen.set(false);
    return true;
  }
}
