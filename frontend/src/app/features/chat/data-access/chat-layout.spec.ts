import { TestBed } from '@angular/core/testing';
import { ChatLayout, NARROW_QUERY } from './chat-layout';

/** A controllable `matchMedia` for the one breakpoint: `set` is a window being resized. */
function stubViewport(narrow: boolean) {
  const listeners = new Set<(event: { matches: boolean }) => void>();
  const asked: string[] = [];
  const query = {
    matches: narrow,
    addEventListener: (_: string, listener: (event: { matches: boolean }) => void) =>
      listeners.add(listener),
    removeEventListener: (_: string, listener: (event: { matches: boolean }) => void) =>
      listeners.delete(listener),
  };
  vi.stubGlobal('matchMedia', (text: string) => {
    asked.push(text);
    return query;
  });
  return {
    asked,
    listeners,
    set(next: boolean) {
      query.matches = next;
      listeners.forEach((listener) => listener({ matches: next }));
    },
  };
}

const layout = () => {
  TestBed.configureTestingModule({ providers: [ChatLayout] });
  return TestBed.inject(ChatLayout);
};

describe('ChatLayout', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    TestBed.resetTestingModule();
  });

  it('asks about the 45rem breakpoint, and starts with the list open beside the conversation on a wide window', () => {
    const viewport = stubViewport(false);
    const chats = layout();

    expect(viewport.asked).toContain(NARROW_QUERY);
    expect(NARROW_QUERY).toBe('(max-width: 45rem)');
    expect(chats.narrow()).toBe(false);
    expect(chats.listOpen()).toBe(true);
    expect(chats.drawerOpen()).toBe(false); // a column is not a drawer
  });

  it('starts with the list closed on a narrow window, and an open list there is a drawer', () => {
    stubViewport(true);
    const chats = layout();

    expect(chats.narrow()).toBe(true);
    expect(chats.listOpen()).toBe(false);
    expect(chats.drawerOpen()).toBe(false);

    chats.toggle();
    expect(chats.listOpen()).toBe(true);
    expect(chats.drawerOpen()).toBe(true);
  });

  it('closes only a drawer: on a wide window the column stays, and it says what it did', () => {
    stubViewport(false);
    const wide = layout();
    expect(wide.closeDrawer()).toBe(false);
    expect(wide.listOpen()).toBe(true);
    TestBed.resetTestingModule();

    stubViewport(true);
    const narrow = layout();
    expect(narrow.closeDrawer()).toBe(false); // already closed
    narrow.toggle();
    expect(narrow.closeDrawer()).toBe(true);
    expect(narrow.listOpen()).toBe(false);
  });

  it('follows the window across the breakpoint, and stops listening when it is destroyed', () => {
    const viewport = stubViewport(false);
    const chats = layout();
    chats.toggle(); // hidden on purpose, on a wide window
    expect(chats.listOpen()).toBe(false);

    viewport.set(true);
    expect(chats.narrow()).toBe(true);
    expect(chats.listOpen()).toBe(false); // out of the way

    viewport.set(false);
    expect(chats.narrow()).toBe(false);
    expect(chats.listOpen()).toBe(true); // back beside the conversation

    TestBed.resetTestingModule();
    expect(viewport.listeners.size).toBe(0);
  });

  it('keeps a request to focus the toggle button until somebody takes it, and gives it out once', () => {
    stubViewport(true);
    const chats = layout();
    expect(chats.takeToggleFocus()).toBe(false);

    chats.requestToggleFocus();

    expect(chats.takeToggleFocus()).toBe(true);
    expect(chats.takeToggleFocus()).toBe(false);
  });

  it('works where there is no matchMedia (it is a wide window then)', () => {
    vi.stubGlobal('matchMedia', undefined);
    const chats = layout();

    expect(chats.narrow()).toBe(false);
    expect(chats.listOpen()).toBe(true);
  });
});
