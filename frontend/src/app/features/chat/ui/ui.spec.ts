import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideMarkdown } from 'ngx-markdown';
import { AnswerRenderer } from '../../../shared/markdown/answer-renderer';
import type { ChatSummary } from '../../../shared/api/models';
import { ChatListComponent } from './chat-list.component';
import { COMPOSER_MAX_CHARS, ComposerComponent } from './composer.component';
import { MessageListComponent, MessageView } from './message-list.component';

const HOSTILE = '<img src=x onerror="window.__pwned=true">';
const pwned = () => (window as unknown as Record<string, unknown>)['__pwned'];

afterEach(() => delete (window as unknown as Record<string, unknown>)['__pwned']);

// ---------------------------------------------------------------------------------------------------------------- chat list

@Component({
  imports: [ChatListComponent],
  template: `<app-chat-list
    [chats]="chats()"
    [activeId]="activeId()"
    [loading]="loading()"
    [error]="error()"
    (deleteRequested)="deleted.push($event)"
    (navigated)="navigated = navigated + 1"
  />`,
})
class ListHost {
  readonly chats = signal<ChatSummary[]>([]);
  readonly activeId = signal<string | null>(null);
  readonly loading = signal(false);
  readonly error = signal<string | null>(null);
  readonly deleted: ChatSummary[] = [];
  navigated = 0;
}

const chat = (id: string, title: string): ChatSummary => ({
  id,
  title,
  createdAt: '2026-11-17T10:00:00Z',
  updatedAt: '2026-11-17T10:05:00Z',
});

async function renderList(chats: ChatSummary[], activeId: string | null = null) {
  TestBed.configureTestingModule({ providers: [provideRouter([])] });
  const fixture = TestBed.createComponent(ListHost);
  fixture.componentInstance.chats.set(chats);
  fixture.componentInstance.activeId.set(activeId);
  await fixture.whenStable();
  return { fixture, host: fixture.componentInstance, root: fixture.nativeElement as HTMLElement };
}

describe('ChatListComponent', () => {
  it('links each chat, marks the open one, and offers a new chat', async () => {
    const { root } = await renderList([chat('a', 'Leave policy'), chat('b', 'Travel')], 'b');

    expect((root.querySelector('a[href="/chat"]') as HTMLElement).textContent).toContain(
      'New chat',
    );
    const links = Array.from(root.querySelectorAll('a.title')) as HTMLAnchorElement[];
    expect(links.map((a) => a.getAttribute('href'))).toEqual(['/chat/a', '/chat/b']);
    expect(links.map((a) => a.getAttribute('aria-current'))).toEqual([null, 'page']);
  });

  it('shows a title somebody typed as text, never as markup (A11)', async () => {
    const { root } = await renderList([chat('a', HOSTILE)]);

    expect(root.querySelector('a.title')?.textContent).toContain(HOSTILE);
    expect(root.querySelector('img')).toBeNull();
    expect(pwned()).toBeUndefined();
  });

  it('asks to delete a chat, naming it for screen readers', async () => {
    const { host, root, fixture } = await renderList([chat('a', 'Leave policy')]);
    const button = root.querySelector('button') as HTMLButtonElement;

    expect(button.getAttribute('aria-label')).toBe('Delete the chat Leave policy');
    button.click();
    await fixture.whenStable();

    expect(host.deleted.map((c) => c.id)).toEqual(['a']);
  });

  it('says so when there are no chats, but not while loading or after an error', async () => {
    const { host, root, fixture } = await renderList([]);
    expect(root.textContent).toContain('No chats yet');

    host.loading.set(true);
    await fixture.whenStable();
    expect(root.textContent).not.toContain('No chats yet');

    host.loading.set(false);
    host.error.set('The list is unavailable.');
    await fixture.whenStable();
    expect(root.textContent).not.toContain('No chats yet');
    expect(root.querySelector('[role=alert]')?.textContent).toContain('The list is unavailable.');
  });
});

// ------------------------------------------------------------------------------------------------------------ message list

@Component({
  imports: [MessageListComponent],
  template: `<app-message-list [messages]="messages()" [busy]="busy()" />`,
})
class MessagesHost {
  readonly messages = signal<MessageView[]>([]);
  readonly busy = signal(false);
}

const message = (over: Partial<MessageView> & Pick<MessageView, 'role' | 'text'>): MessageView => ({
  key: `${over.role}-${over.text.length}`,
  citations: [],
  state: 'complete',
  ...over,
});

async function renderMessages(messages: MessageView[], busy = false) {
  TestBed.configureTestingModule({ providers: [provideMarkdown(), AnswerRenderer] });
  vi.spyOn(console, 'warn').mockImplementation(() => undefined);
  const fixture = TestBed.createComponent(MessagesHost);
  fixture.componentInstance.messages.set(messages);
  fixture.componentInstance.busy.set(busy);
  await fixture.whenStable();
  return { fixture, host: fixture.componentInstance, root: fixture.nativeElement as HTMLElement };
}

describe('MessageListComponent', () => {
  it('shows what the user typed as text, hostile markup included (A9)', async () => {
    const { root } = await renderMessages([
      message({ role: 'user', text: `${HOSTILE} <b>bold?</b>` }),
    ]);

    expect(root.querySelector('.user')?.textContent).toContain(`${HOSTILE} <b>bold?</b>`);
    expect(root.querySelector('.user img, .user b')).toBeNull();
    expect(pwned()).toBeUndefined();
  });

  it("renders the assistant's markdown, and removes images, scripts, event handlers and bad links", async () => {
    const { root } = await renderMessages([
      message({
        role: 'assistant',
        text: `**24 days** of leave.\n\n${HOSTILE}\n\n<script>window.__pwned=true</script>\n\n[click](javascript:window.__pwned=true) and [policy](https://example.test/leave)`,
      }),
    ]);

    await vi.waitFor(() =>
      expect(root.querySelector('.assistant strong')?.textContent).toBe('24 days'),
    );
    expect(root.querySelector('.assistant img, .assistant script')).toBeNull();
    const links = Array.from(root.querySelectorAll('.assistant a')) as HTMLAnchorElement[];
    expect(links.map((a) => a.getAttribute('href'))).toEqual(['https://example.test/leave']);
    expect(links[0].rel).toBe('noopener noreferrer');
    expect(pwned()).toBeUndefined();
  });

  const sourceLines = (root: HTMLElement): string[] =>
    Array.from(root.querySelectorAll('.sources li')).map(
      (li) => li.textContent?.replace(/\s+/g, ' ').trim() ?? '',
    );

  it('hides the [n] markers of the sources the server sent, keeps one it did not send, and lists the sources as text', async () => {
    const { root } = await renderMessages([
      message({
        role: 'assistant',
        text: 'Leave is 24 days [1], carry-over 5 [2], and a made-up claim [7].',
        citations: [
          { n: 1, documentId: 'd1', fileName: 'Leave policy.pdf', page: 3 },
          { n: 2, documentId: 'd2', fileName: HOSTILE + '.pdf', page: 9 },
        ],
      }),
    ]);

    await vi.waitFor(() =>
      expect(root.querySelector('.assistant')?.textContent).toContain('Leave is 24 days,'),
    );
    const answer = root.querySelector('app-markdown')?.textContent ?? '';
    expect(answer).toContain('carry-over 5, and a made-up claim [7].');
    expect(answer).not.toContain('[1]');
    expect(answer).not.toContain('[2]');
    expect(root.querySelector('button.cite')).toBeNull();
    expect(sourceLines(root)).toEqual(['1 Leave policy.pdf, page 3', `2 ${HOSTILE}.pdf, page 9`]);
    expect(root.querySelector('.sources img')).toBeNull();
    expect(pwned()).toBeUndefined();
  });

  it('numbers the sources 1, 2, 3 in the order the answer uses them, not by the numbers the model wrote', async () => {
    const { root } = await renderMessages([
      message({
        role: 'assistant',
        text: 'Notice period is 10 days [5]. Maternity leave is 180 days [3]. Notice again [5].',
        citations: [
          { n: 3, documentId: 'hr', fileName: 'HR Policy Manual.pdf', page: 82 },
          { n: 5, documentId: 'hr', fileName: 'HR Policy Manual.pdf', page: 78 },
          { n: 9, documentId: 'tax', fileName: 'Tax guide.pdf', page: 2 },
        ],
      }),
    ]);

    await vi.waitFor(() => expect(sourceLines(root)).toHaveLength(2));
    expect(sourceLines(root)).toEqual([
      '1 HR Policy Manual.pdf, pages 78, 82',
      '2 Tax guide.pdf, page 2',
    ]);
    expect(root.querySelector('app-markdown')?.textContent).not.toMatch(/\[\d+\]/);
  });

  it('shows no sources block when the server sent none', async () => {
    const { root } = await renderMessages([
      message({ role: 'assistant', text: 'I could not find that in your documents.' }),
    ]);

    await vi.waitFor(() => expect(root.querySelector('.assistant')?.textContent).toContain('find'));
    expect(root.querySelector('.sources-block')).toBeNull();
    expect(root.querySelector('[aria-label="Sources"]')).toBeNull();
  });

  it('hides every marker while the answer is streaming, including the start of the next one (the sources arrive at the end)', async () => {
    const { root } = await renderMessages(
      [message({ role: 'assistant', text: 'So far [1] and then [', state: 'streaming' })],
      true,
    );

    await vi.waitFor(() =>
      expect(root.querySelector('app-markdown')?.textContent?.trim()).toBe('So far and then'),
    );
    expect(root.querySelector('.sources-block')).toBeNull();
  });

  it('hides the markers of a stopped partial answer too', async () => {
    const { root } = await renderMessages([
      message({ role: 'assistant', text: 'Half an answer [2]', state: 'stopped' }),
    ]);

    await vi.waitFor(() =>
      expect(root.querySelector('app-markdown')?.textContent?.trim()).toBe('Half an answer'),
    );
  });

  it('says it is thinking before the first word, and that a stopped answer was not saved', async () => {
    const { host, root, fixture } = await renderMessages(
      [message({ role: 'assistant', text: '', state: 'streaming' })],
      true,
    );
    expect(root.textContent).toContain('Thinking…');

    host.messages.set([message({ role: 'assistant', text: 'Part of an', state: 'stopped' })]);
    host.busy.set(false);
    await fixture.whenStable();

    expect(root.textContent).toContain('Stopped. This partial answer was not saved.');
    expect(root.textContent).not.toContain('Thinking…');
  });

  it('announces progress and completion to screen readers without reading out every token', async () => {
    const { host, root, fixture } = await renderMessages(
      [message({ role: 'assistant', text: 'x', state: 'streaming' })],
      true,
    );
    const status = () => root.querySelector('[role=status]')?.textContent?.trim();

    expect(status()).toBe('DocuMind is answering.');
    expect(root.querySelector('ol')?.getAttribute('aria-busy')).toBe('true');

    host.messages.set([message({ role: 'assistant', text: 'x', state: 'complete' })]);
    host.busy.set(false);
    await fixture.whenStable();

    expect(status()).toBe('The answer is ready.');
  });
});

// ---------------------------------------------------------------------------------------------------------------- composer

@Component({
  imports: [ComposerComponent],
  template: `<app-composer
    [(value)]="text"
    [busy]="busy()"
    (send)="sent = sent + 1"
    (stop)="stopped = stopped + 1"
  />`,
})
class ComposerHost {
  readonly text = signal('');
  readonly busy = signal(false);
  sent = 0;
  stopped = 0;
}

async function renderComposer() {
  TestBed.configureTestingModule({});
  const fixture = TestBed.createComponent(ComposerHost);
  await fixture.whenStable();
  const root = fixture.nativeElement as HTMLElement;
  const box = () => root.querySelector('textarea') as HTMLTextAreaElement;
  const type = async (value: string) => {
    box().value = value;
    box().dispatchEvent(new Event('input'));
    await fixture.whenStable();
  };
  const key = (init: KeyboardEventInit) => {
    const event = new KeyboardEvent('keydown', { bubbles: true, cancelable: true, ...init });
    box().dispatchEvent(event);
    return event;
  };
  return { fixture, host: fixture.componentInstance, root, box, type, key };
}

describe('ComposerComponent', () => {
  it('sends on Enter, and not on Shift+Enter', async () => {
    const { host, type, key } = await renderComposer();
    await type('What is the leave policy?');

    const shift = key({ key: 'Enter', shiftKey: true });
    expect(host.sent).toBe(0);
    expect(shift.defaultPrevented).toBe(false); // a new line

    const enter = key({ key: 'Enter' });
    expect(host.sent).toBe(1);
    expect(enter.defaultPrevented).toBe(true);
  });

  it('does not send on the Enter that confirms a word in an input method (typing Hindi)', async () => {
    const { host, type, key } = await renderComposer();
    await type('नमस्ते');

    key({ key: 'Enter', isComposing: true });

    expect(host.sent).toBe(0);
  });

  it('sends with the Send button, and the two-way value follows the typing', async () => {
    const { host, fixture, root, type } = await renderComposer();
    await type('hello');
    expect(host.text()).toBe('hello');

    (root.querySelector('button[type=submit]') as HTMLButtonElement).click();
    await fixture.whenStable();

    expect(host.sent).toBe(1);
  });

  it('cannot send an empty or blank question', async () => {
    const { host, root, type, key } = await renderComposer();
    const send = root.querySelector('button[type=submit]') as HTMLButtonElement;
    expect(send.disabled).toBe(true);

    await type('   \n ');
    key({ key: 'Enter' });

    expect(host.sent).toBe(0);
    expect((root.querySelector('button[type=submit]') as HTMLButtonElement).disabled).toBe(true);
  });

  it('shows Stop instead of Send while an answer arrives, and does not send then', async () => {
    const { host, fixture, root, type, key } = await renderComposer();
    await type('a question');

    host.busy.set(true);
    await fixture.whenStable();

    expect(root.querySelector('button[type=submit]')).toBeNull();
    const stop = root.querySelector(
      'button[aria-label="Stop generating the answer"]',
    ) as HTMLButtonElement;
    stop.click();
    expect(host.stopped).toBe(1);
    key({ key: 'Enter' });
    expect(host.sent).toBe(0);
  });

  it('limits the box to the length the API accepts and counts near the limit', async () => {
    const { root, box, type, fixture } = await renderComposer();

    expect(box().getAttribute('maxlength')).toBe(String(COMPOSER_MAX_CHARS));
    expect(root.querySelector('.count')).toBeNull();

    await type('x'.repeat(COMPOSER_MAX_CHARS - 50));
    await fixture.whenStable();

    expect(root.querySelector('.count')?.textContent).toContain(
      `${COMPOSER_MAX_CHARS - 50} / ${COMPOSER_MAX_CHARS}`,
    );
  });

  it('shows what the page puts in the box (a question that could not be sent comes back)', async () => {
    const { host, fixture, box } = await renderComposer();

    host.text.set('Restored question');
    await fixture.whenStable();
    await fixture.whenStable();

    expect(box().value).toBe('Restored question');
  });
});

describe('MessageListComponent while an answer streams (review)', () => {
  it('does not re-render the answers that are already finished on every token of the one that is arriving', async () => {
    const { host, root, fixture } = await renderMessages([
      { key: 'u1', role: 'user', text: 'first question', citations: [], state: 'complete' },
      {
        key: 'a1',
        role: 'assistant',
        text: 'First answer [1]',
        citations: [{ n: 1, documentId: 'd', fileName: 'a.pdf', page: 1 }],
        state: 'complete',
      },
      { key: 'a2', role: 'assistant', text: '', citations: [], state: 'streaming' },
    ]);
    await vi.waitFor(() =>
      expect(root.querySelector('app-markdown')?.textContent?.trim()).toBe('First answer'),
    );
    const renderer = fixture.debugElement.injector.get(AnswerRenderer);
    const toFragment = vi.spyOn(renderer, 'toFragment');

    let streamed = '';
    for (const token of ['The ', 'second ', 'answer ', 'is ', 'arriving']) {
      streamed += token;
      host.messages.update((list) =>
        list.map((m) => (m.key === 'a2' ? { ...m, text: streamed } : m)),
      );
      await fixture.whenStable();
      await new Promise((resolve) => requestAnimationFrame(() => resolve(undefined)));
    }
    await new Promise((resolve) => setTimeout(resolve, 60));

    const painted = toFragment.mock.calls.map(([markdown]) => markdown);
    expect(painted.length).toBeGreaterThan(0);
    expect(painted.every((markdown) => !markdown.startsWith('First answer'))).toBe(true);
  });
});

// ------------------------------------------------------------------------------------------------- console layout (ADR-016)

describe('ChatListComponent in the console layout', () => {
  it('says a link was followed, for New chat and for a chat, so the page can close its drawer', async () => {
    const { host, root, fixture } = await renderList([chat('a', 'Leave policy')]);
    vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);

    (root.querySelector('a.new') as HTMLAnchorElement).click();
    (root.querySelector('a.title') as HTMLAnchorElement).click();
    await fixture.whenStable();

    expect(host.navigated).toBe(2);
  });

  it('labels the list "Recent" only when there are chats, and puts the title and the time on separate lines', async () => {
    const empty = await renderList([]);
    expect(empty.root.querySelector('.heading')).toBeNull();
    TestBed.resetTestingModule();

    const { root } = await renderList([chat('a', 'Leave policy')]);
    expect(root.querySelector('.heading')?.textContent).toBe('Recent');
    expect(root.querySelector('a.title .t')?.textContent).toBe('Leave policy');
    // Any zone: 10:05 UTC on the 17th is the 16th, 17th or 18th somewhere.
    expect(root.querySelector('a.title .when')?.textContent).toMatch(
      /^Nov 1[678], \d{1,2}:\d{2} [AP]M$/,
    );
  });

  describe('with the clock pinned', () => {
    beforeEach(() => vi.useFakeTimers({ toFake: ['Date'] }));
    afterEach(() => vi.useRealTimers());

    it('shows the time of day for a chat from this year, and the year for an older one (the day alone would be ambiguous)', async () => {
      vi.setSystemTime(new Date('2026-11-20T12:00:00Z'));
      const older: ChatSummary = {
        ...chat('b', 'Travel'),
        updatedAt: '2025-06-15T10:00:00Z',
      };
      const { root } = await renderList([chat('a', 'Leave policy'), older]);

      const when = Array.from(root.querySelectorAll('a.title .when')).map((e) => e.textContent);
      expect(when[0]).toMatch(/^Nov 1[678], \d{1,2}:\d{2} [AP]M$/);
      expect(when[1]).toMatch(/^Jun 1[456], 2025$/); // 10:00 UTC on the 15th is the 14th, 15th or 16th somewhere
    });
  });

  it('puts the whole title in a tooltip (the row cuts a long one short with an ellipsis)', async () => {
    const { root } = await renderList([chat('a', 'A very long title about the leave policy')]);

    expect(root.querySelector('a.title')?.getAttribute('title')).toBe(
      'A very long title about the leave policy',
    );
  });
});

describe('MessageListComponent in the console layout', () => {
  it('shows the thinking orb, with the words, only until the first word of the answer arrives', async () => {
    const { host, root, fixture } = await renderMessages(
      [
        message({ role: 'user', text: 'q' }),
        message({ role: 'assistant', text: '', state: 'streaming' }),
      ],
      true,
    );

    expect(root.querySelector('.thinking app-thinking-orb')).not.toBeNull();
    expect(root.querySelector('.thinking')?.textContent).toContain('Thinking…');

    host.messages.set([
      message({ role: 'user', text: 'q' }),
      message({ key: 'a', role: 'assistant', text: 'So far', state: 'streaming' }),
    ]);
    await fixture.whenStable();
    expect(root.querySelector('.thinking')).toBeNull();
  });

  it('shows no orb for an answer that was stopped or has finished', async () => {
    const { root } = await renderMessages([
      message({ role: 'user', text: 'q1' }),
      message({ key: 'a1', role: 'assistant', text: '', state: 'stopped' }),
      message({ key: 'u2', role: 'user', text: 'q2' }),
      message({ key: 'a2', role: 'assistant', text: 'Done.', state: 'complete' }),
    ]);

    expect(root.querySelector('app-thinking-orb')).toBeNull();
  });

  it('shows each question as a headline, and only a later question is not the first child (the stylesheet draws the dashed rule on those)', async () => {
    const { root } = await renderMessages([
      message({ role: 'user', text: 'First question?' }),
      message({ key: 'a1', role: 'assistant', text: 'First answer.' }),
      message({ key: 'u2', role: 'user', text: 'Second question?' }),
    ]);

    const questions = Array.from(root.querySelectorAll('li.user'));
    expect(questions.map((li) => li.querySelector('.ask')?.textContent)).toEqual([
      'First question?',
      'Second question?',
    ]);
    expect(questions[0].matches(':first-child')).toBe(true);
    expect(questions[1].matches(':first-child')).toBe(false); // the stylesheet draws the rule on this one only
  });
});

describe('ComposerComponent in the console layout', () => {
  it('always says how to send, names its round buttons for screen readers, and shows the count beside the hint only near the limit', async () => {
    const { root, type } = await renderComposer();

    expect(root.querySelector('.foot')?.textContent).toContain('Enter to send');
    expect(root.querySelector('button[type=submit]')?.getAttribute('aria-label')).toBe(
      'Send the question',
    );
    expect(root.querySelector('textarea')?.getAttribute('aria-label')).toBe(
      'Ask a question about your documents',
    );
    expect(root.querySelector('.foot .count')).toBeNull();

    await type('x'.repeat(COMPOSER_MAX_CHARS - 100));
    expect(root.querySelector('.foot .count')?.textContent).toContain(`/ ${COMPOSER_MAX_CHARS}`);
  });
});

describe('MessageListComponent tool status line (M6 A1)', () => {
  const streaming = (over: Partial<MessageView> = {}) =>
    message({ key: 'a', role: 'assistant', text: '', state: 'streaming', ...over });
  const line = (root: HTMLElement) => root.querySelector('.thinking .tool-status');

  it('shows the status line in place of the "Thinking…" words, next to the orb, while nothing has been written yet', async () => {
    const { root } = await renderMessages(
      [
        message({ role: 'user', text: 'q' }),
        streaming({ toolStatus: { label: 'Searching your files', outcome: 'running' } }),
      ],
      true,
    );

    expect(line(root)?.textContent?.trim()).toBe('Searching your files');
    expect(root.querySelector('.thinking app-thinking-orb')).not.toBeNull();
    expect(root.querySelector('.thinking')?.textContent).not.toContain('Thinking…');
  });

  it('shows "Thinking…" when no tool is being used', async () => {
    const { root } = await renderMessages([streaming()], true);

    expect(root.querySelector('.thinking')?.textContent).toContain('Thinking…');
    expect(line(root)).toBeNull();
  });

  it('updates the same line when the status changes, and marks a failed call', async () => {
    const { host, root, fixture } = await renderMessages(
      [streaming({ toolStatus: { label: 'Checking your folders', outcome: 'running' } })],
      true,
    );

    host.messages.set([
      streaming({ toolStatus: { label: 'Could not check your folders', outcome: 'failed' } }),
    ]);
    await fixture.whenStable();

    expect(line(root)?.textContent?.trim()).toBe('Could not check your folders');
    expect(line(root)?.getAttribute('data-outcome')).toBe('failed');
  });

  it('removes the line as soon as the first word of the answer arrives', async () => {
    const { host, root, fixture } = await renderMessages(
      [streaming({ toolStatus: { label: 'Searching your files', outcome: 'running' } })],
      true,
    );

    host.messages.set([
      streaming({
        text: 'Found it',
        toolStatus: { label: 'Searching your files', outcome: 'done' },
      }),
    ]);
    await fixture.whenStable();

    expect(root.querySelector('.tool-status')).toBeNull();
    expect(root.textContent).not.toContain('Searching your files');
  });

  it('shows no line for an answer that was stopped or has finished, even if a status is still set', async () => {
    const status = { label: 'Searching your files', outcome: 'running' } as const;
    const { root } = await renderMessages([
      message({ key: 'a1', role: 'assistant', text: '', state: 'stopped', toolStatus: status }),
      message({
        key: 'a2',
        role: 'assistant',
        text: 'Done.',
        state: 'complete',
        toolStatus: status,
      }),
    ]);

    expect(root.querySelector('.tool-status')).toBeNull();
  });

  it('puts the line in a polite live region that does not exist while tokens stream, and puts no text in attributes', async () => {
    const { host, root, fixture } = await renderMessages(
      [streaming({ toolStatus: { label: 'Reading document details', outcome: 'running' } })],
      true,
    );
    const region = root.querySelector('.thinking [aria-live]');
    expect(region?.getAttribute('aria-live')).toBe('polite');
    expect(region?.textContent).toContain('Reading document details');
    expect(root.querySelector('[title]')).toBeNull();
    for (const element of Array.from(root.querySelectorAll('[aria-label]'))) {
      expect(element.getAttribute('aria-label')).not.toContain('Reading document details');
    }

    host.messages.set([streaming({ text: 'A' })]);
    await fixture.whenStable();
    host.messages.set([streaming({ text: 'A few more words' })]);
    await fixture.whenStable();

    expect(root.querySelector('.thinking')).toBeNull();
    expect(root.querySelector('[aria-live]')).toBeNull();
  });

  it('renders the label as text, not as markup', async () => {
    const { root } = await renderMessages(
      [streaming({ toolStatus: { label: '<b>bold</b>', outcome: 'running' } })],
      true,
    );

    expect(line(root)?.querySelector('b')).toBeNull();
    expect(line(root)?.textContent).toContain('<b>bold</b>');
  });
});
