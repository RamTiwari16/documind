import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { MatDialog } from '@angular/material/dialog';
import { provideRouter } from '@angular/router';
import { AuthSession } from '../../../core/auth/auth-session';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import type { Role, UserProfile } from '../../../shared/api/models';
import { SettingsPage } from './settings.page';

/**
 * What `GET /api/me/memories` returns (plan M5). Defined here, not imported: the client and its models are generated after the backend work,
 * so the page is exercised through the URLs only.
 */
interface MemoryRow {
  id: string;
  text: string;
  createdAt: string;
}

const A = '8f14e45f-ceea-467a-9575-1e6a1c0a5d01';
const B = '9a24e45f-ceea-467a-9575-1e6a1c0a5d02';
const C = '7b34e45f-ceea-467a-9575-1e6a1c0a5d03';
const HOSTILE = '<img src=x onerror="window.__pwned=true"> prefers tables';
const EMAIL = 'ada.lovelace@example.test';

/** Oldest first, as the server sends them. The middle one is what somebody could have typed into the chat on purpose. */
const memories: MemoryRow[] = [
  { id: A, text: 'Prefers short answers', createdAt: '2026-06-10T12:00:00Z' },
  { id: B, text: HOSTILE, createdAt: '2026-06-12T12:00:00Z' },
  { id: C, text: 'Answer in Hindi when I write in Hindi', createdAt: '2026-06-14T12:00:00Z' },
];

const LIST = '/api/me/memories';
const noContent = { status: 204, statusText: 'No Content' };

/** Signs a person in through the real session, as the shell spec does: the page reads who they are from there (and never asks `/api/me`). */
function signIn(profile: Partial<UserProfile> = {}): void {
  TestBed.inject(AuthSession).login(EMAIL, 'pw').subscribe();
  TestBed.inject(HttpTestingController)
    .expectOne('/api/auth/login')
    .flush({
      accessToken: 't',
      tokenType: 'Bearer',
      expiresIn: 900,
      user: {
        id: 'u1',
        email: EMAIL,
        displayName: 'Ada Lovelace',
        role: 'Viewer',
        department: 'Compliance',
        language: 'en',
        ...profile,
      },
    });
}

interface RenderOptions {
  /** `null`: nobody is signed in (the session ended while the page was open). */
  profile?: Partial<UserProfile> | null;
  /** The answer to the memories request. `pending` leaves it unanswered so the loading state can be seen. */
  response?: MemoryRow[] | 'fail' | 'pending';
}

async function render({ profile = {}, response = memories }: RenderOptions = {}) {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      provideRouter([]),
    ],
  });
  if (profile !== null) {
    signIn(profile);
  }

  const fixture = TestBed.createComponent(SettingsPage);
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  const request = http.expectOne(LIST);
  if (response === 'fail') {
    request.flush(
      { detail: 'Your memories are unavailable.' },
      { status: 503, statusText: 'Unavailable' },
    );
  } else if (response !== 'pending') {
    request.flush(response);
  }

  await fixture.whenStable();
  return { fixture, root: fixture.nativeElement as HTMLElement, http, request };
}

const rowsOf = (root: HTMLElement) => Array.from(root.querySelectorAll('app-memory-list li'));
const deleteButtons = (root: HTMLElement) =>
  Array.from(root.querySelectorAll<HTMLButtonElement>('app-memory-list li button'));
const alertOf = (root: HTMLElement) => root.querySelector('[role=alert]');
const factsOf = (root: HTMLElement) =>
  Array.from(root.querySelectorAll('app-about-you dt')).map((term) => [
    term.textContent?.trim(),
    term.nextElementSibling?.textContent?.trim(),
  ]);

/** A keyboard user: focus the row's delete button, then press it. The dialog opens. */
async function askToDelete(
  fixture: { whenStable(): Promise<unknown> },
  root: HTMLElement,
  i: number,
) {
  const button = deleteButtons(root)[i];
  button.focus();
  button.click();
  await fixture.whenStable();
}

/** Presses the dialog's confirm button (Cancel is the first, the confirm the second) and waits for the DELETE it makes. */
async function confirmDeletion(http: HttpTestingController, id: string) {
  (document.querySelectorAll('mat-dialog-actions button')[1] as HTMLButtonElement).click();
  // The dialog reports its answer once it has closed, which takes a moment.
  return vi.waitFor(() =>
    http.expectOne((r) => r.method === 'DELETE' && r.url === `/api/me/memories/${id}`),
  );
}

describe('SettingsPage', () => {
  afterEach(() => {
    // Reset even when a check throws: otherwise one failing test leaves the module instantiated and every later test fails with an unrelated message.
    try {
      TestBed.inject(MatDialog).closeAll();
      TestBed.inject(HttpTestingController).verify();
    } finally {
      delete (window as unknown as Record<string, unknown>)['__pwned'];
      TestBed.resetTestingModule();
    }
  });

  describe('what the assistant remembers (A1)', () => {
    it('shows a loading bar while the memories are on their way, and neither an empty list nor an error', async () => {
      const { fixture, root, request } = await render({ response: 'pending' });

      expect(root.querySelector('mat-progress-bar')?.getAttribute('aria-label')).toMatch(
        /loading/i,
      );
      expect(root.querySelector('app-empty-state')).toBeNull();
      expect(alertOf(root)).toBeNull();
      expect(rowsOf(root)).toHaveLength(0);

      request.flush(memories);
      await fixture.whenStable();

      expect(root.querySelector('mat-progress-bar')).toBeNull();
      expect(rowsOf(root)).toHaveLength(3);
    });

    it('lists the memories oldest first, each with its text and the date it was saved', async () => {
      const { root } = await render();

      const rows = rowsOf(root);
      expect(rows).toHaveLength(3);
      expect(rows[0].textContent).toContain('Prefers short answers');
      expect(rows[1].textContent).toContain(HOSTILE);
      expect(rows[2].textContent).toContain('Answer in Hindi when I write in Hindi');
      const times = rows.map((row) => row.querySelector('time'));
      expect(times.map((t) => t?.getAttribute('datetime'))).toEqual(
        memories.map((m) => m.createdAt),
      );
      expect(
        times.every((t) => /2026/.test(t?.textContent ?? '') && /Jun/.test(t?.textContent ?? '')),
      ).toBe(true);
    });

    it('counts the memories as "n of 20"', async () => {
      const { root } = await render();

      expect(root.textContent).toContain('3 of 20');
    });

    it('shows "20 of 20" when the person is at the limit', async () => {
      const full = Array.from({ length: 20 }, (_, i) => ({
        id: `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`,
        text: `Memory number ${i + 1}`,
        createdAt: '2026-06-10T12:00:00Z',
      }));
      const { root } = await render({ response: full });

      expect(root.textContent).toContain('20 of 20');
      expect(rowsOf(root)).toHaveLength(20);
    });

    it('shows a hostile memory as text: no element is created and nothing runs', async () => {
      const { root } = await render();

      expect(root.querySelector('app-memory-list img')).toBeNull();
      expect(root.querySelector('app-memory-list')?.textContent).toContain(HOSTILE);
      expect((window as unknown as Record<string, unknown>)['__pwned']).toBeUndefined();
    });

    it('gives each delete button a name that says which memory it deletes', async () => {
      const { root } = await render();

      const names = deleteButtons(root).map((b) => b.getAttribute('aria-label'));
      expect(names[0]).toContain('Prefers short answers');
      expect(names[1]).toContain(HOSTILE);
      expect(names[2]).toContain('Answer in Hindi when I write in Hindi');
      expect(names.every((name) => /^Delete/.test(name ?? ''))).toBe(true);
    });

    it('says there is nothing yet, and tells the person how to make the assistant remember something', async () => {
      const { root } = await render({ response: [] });

      expect(root.querySelector('app-empty-state h2')?.textContent?.trim()).toBeTruthy();
      expect(root.querySelector('app-empty-state')?.textContent).toContain(
        'Remember that I prefer short answers',
      );
      expect(root.querySelector('app-memory-list li')).toBeNull();
      expect(alertOf(root)).toBeNull();
    });

    it('does not offer any way to add a memory here: memories are made in the chat, on request', async () => {
      const { root } = await render({ response: [] });

      expect(root.querySelector('form')).toBeNull();
      expect(root.querySelector('input, textarea')).toBeNull();
    });
  });

  describe('when the memories cannot be loaded (A1)', () => {
    it('shows the server message as an alert, and neither the list nor the empty state', async () => {
      const { root } = await render({ response: 'fail' });

      expect(alertOf(root)?.textContent).toContain('Your memories are unavailable.');
      expect(root.querySelector('app-empty-state')).toBeNull();
      expect(rowsOf(root)).toHaveLength(0);
      expect(root.querySelector('mat-progress-bar')).toBeNull();
    });

    it('offers "Try again", which asks again and then shows the list', async () => {
      const { fixture, root, http } = await render({ response: 'fail' });
      const retry = Array.from(root.querySelectorAll('button')).find(
        (b) => b.textContent?.trim() === 'Try again',
      );
      expect(retry).toBeDefined();

      retry?.click();
      http.expectOne(LIST).flush(memories);
      await fixture.whenStable();

      expect(alertOf(root)).toBeNull();
      expect(rowsOf(root)).toHaveLength(3);
    });

    it('still shows who the assistant thinks the person is: that comes from the session, not from the server call', async () => {
      const { root } = await render({ response: 'fail' });

      expect(factsOf(root)[0]).toEqual(['Name', 'Ada Lovelace']);
    });
  });

  describe('deleting a memory (A1, A2)', () => {
    it('asks first, names the memory as text in the question, and sends nothing until the person confirms', async () => {
      const { fixture, root, http } = await render();

      await askToDelete(fixture, root, 1);

      const content = document.querySelector('mat-dialog-content') as HTMLElement;
      expect(content.textContent).toContain(HOSTILE);
      expect(content.querySelector('img')).toBeNull();
      expect(
        (document.querySelectorAll('mat-dialog-actions button')[1] as HTMLElement).textContent,
      ).toContain('Delete');
      http.expectNone((r) => r.method === 'DELETE');
      expect(rowsOf(root)).toHaveLength(3);
    });

    it('keeps the row, with its button disabled, until the server answers 204, then removes it and updates the count', async () => {
      const { fixture, root, http } = await render();

      await askToDelete(fixture, root, 0);
      const request = await confirmDeletion(http, A);
      await fixture.whenStable();

      expect(rowsOf(root)).toHaveLength(3); // the server has not answered: nothing is removed yet
      expect(deleteButtons(root)[0].disabled).toBe(true);
      expect(root.textContent).toContain('3 of 20');

      request.flush(null, noContent);
      await fixture.whenStable();

      expect(rowsOf(root)).toHaveLength(2);
      expect(rowsOf(root)[0].textContent).toContain(HOSTILE);
      expect(rowsOf(root)[1].textContent).toContain('Answer in Hindi');
      expect(root.textContent).toContain('2 of 20');
      expect(alertOf(root)).toBeNull();
    });

    it('does not delete when the person cancels', async () => {
      const { fixture, root, http } = await render();
      await askToDelete(fixture, root, 0);

      (document.querySelectorAll('mat-dialog-actions button')[0] as HTMLButtonElement).click();
      await vi.waitFor(() => expect(document.querySelector('mat-dialog-container')).toBeNull());
      await fixture.whenStable();

      http.expectNone((r) => r.method === 'DELETE');
      expect(rowsOf(root)).toHaveLength(3);
      expect(deleteButtons(root).every((b) => !b.disabled)).toBe(true);
    });

    it('counts a 404 as already gone: the row disappears and there is no error', async () => {
      const { fixture, root, http } = await render();
      await askToDelete(fixture, root, 2);
      const request = await confirmDeletion(http, C);

      request.flush(
        { detail: 'That memory was not found.' },
        { status: 404, statusText: 'Not Found' },
      );
      await fixture.whenStable();

      expect(rowsOf(root)).toHaveLength(2);
      expect(root.textContent).not.toContain('Answer in Hindi');
      expect(alertOf(root)).toBeNull();
      expect(root.textContent).toContain('2 of 20');
    });

    it('keeps the row and shows an alert with the server message when the delete fails, and the button works again', async () => {
      const { fixture, root, http } = await render();
      await askToDelete(fixture, root, 0);
      const request = await confirmDeletion(http, A);

      request.flush({ detail: 'Deleting is unavailable.' }, { status: 503, statusText: 'Down' });
      await fixture.whenStable();

      expect(rowsOf(root)).toHaveLength(3);
      expect(alertOf(root)?.textContent).toContain('Deleting is unavailable.');
      expect(deleteButtons(root)[0].disabled).toBe(false);
      expect(root.textContent).toContain('3 of 20');
      expect(root.querySelector('app-empty-state')).toBeNull(); // a failed delete is not "no memories"
    });

    it('shows the empty state when the last memory is deleted', async () => {
      const { fixture, root, http } = await render({ response: [memories[0]] });
      await askToDelete(fixture, root, 0);
      const request = await confirmDeletion(http, A);

      request.flush(null, noContent);
      await fixture.whenStable();

      expect(rowsOf(root)).toHaveLength(0);
      expect(root.querySelector('app-empty-state')?.textContent).toContain(
        'Remember that I prefer short answers',
      );
    });

    it('does not leave keyboard focus on nothing after a delete: it goes somewhere inside the page', async () => {
      const { fixture, root, http } = await render();
      await askToDelete(fixture, root, 1); // the row that is about to disappear had the focus
      const request = await confirmDeletion(http, B);

      request.flush(null, noContent);
      await fixture.whenStable();

      await vi.waitFor(() => {
        expect(document.activeElement).not.toBe(document.body);
        expect(root.contains(document.activeElement)).toBe(true);
      });
    });

    it('does not leave keyboard focus on nothing when the last memory is deleted either', async () => {
      const { fixture, root, http } = await render({ response: [memories[0]] });
      await askToDelete(fixture, root, 0);
      const request = await confirmDeletion(http, A);

      request.flush(null, noContent);
      await fixture.whenStable();

      await vi.waitFor(() => {
        expect(document.activeElement).not.toBe(document.body);
        expect(root.contains(document.activeElement)).toBe(true);
      });
    });
  });

  describe('what the assistant knows about the person (A1)', () => {
    it('shows the name, role, department and language from the signed-in profile', async () => {
      const { root } = await render();

      expect(factsOf(root)).toEqual([
        ['Name', 'Ada Lovelace'],
        ['Role', 'Viewer'],
        ['Department', 'Compliance'],
        ['Language', 'English'],
      ]);
    });

    it.each<Role>(['Viewer', 'Manager', 'Admin'])(
      'is the same page for a %s: the profile and the memories, with no role check',
      async (role) => {
        const { root } = await render({ profile: { role } });

        expect(factsOf(root)[1]).toEqual(['Role', role]);
        expect(rowsOf(root)).toHaveLength(3);
        expect(root.querySelector('h1')?.textContent?.trim()).toBe('Settings');
      },
    );

    it('says "No department" when the person has none', async () => {
      const { root } = await render({ profile: { department: '' } });

      expect(factsOf(root)[2]).toEqual(['Department', 'No department']);
    });

    it('shows the language of a Hindi speaker as Hindi', async () => {
      const { root } = await render({ profile: { language: 'hi' } });

      expect(factsOf(root)[3]).toEqual(['Language', 'Hindi']);
    });

    it('never shows the e-mail address, in the text or anywhere else in the page', async () => {
      const { root } = await render();

      expect(root.textContent).not.toContain(EMAIL);
      expect(root.textContent).not.toContain('@');
      expect(root.innerHTML).not.toContain(EMAIL);
      expect(root.querySelector('a[href^="mailto:"]')).toBeNull();
    });

    it('shows a hostile display name as text', async () => {
      const { root } = await render({ profile: { displayName: HOSTILE } });

      expect(factsOf(root)[0]?.[1]).toBe(HOSTILE);
      expect(root.querySelector('app-about-you img')).toBeNull();
      expect((window as unknown as Record<string, unknown>)['__pwned']).toBeUndefined();
    });

    it('does not break, and shows no "undefined" or e-mail, when nobody is signed in any more', async () => {
      const { root } = await render({ profile: null });

      expect(rowsOf(root)).toHaveLength(3);
      expect(root.textContent).not.toMatch(/undefined|null/);
      expect(root.textContent).not.toContain('@');
    });
  });

  describe('the look and the labels (A1, A4)', () => {
    it('is a page of the console look: a header with a caption, the title Settings and a line of explanation', async () => {
      const { root } = await render();

      const header = root.querySelector('section.page > header.dm-head');
      expect(header).not.toBeNull();
      expect(header?.querySelector('.dm-caption')?.textContent?.trim()).toBeTruthy();
      expect(header?.querySelector('h1')?.textContent?.trim()).toBe('Settings');
      expect(header?.querySelector('.dm-sub')?.textContent?.trim()).toBeTruthy();
      expect(root.querySelectorAll('h1')).toHaveLength(1);
    });

    it('puts the profile and the memories in cards, each a labelled region', async () => {
      const { root } = await render();

      const cards = Array.from(root.querySelectorAll('section.dm-card'));
      expect(cards.length).toBeGreaterThanOrEqual(2);
      const names = cards.map((card) => {
        const labelledBy = card.getAttribute('aria-labelledby');
        const heading = labelledBy === null ? null : root.querySelector(`[id="${labelledBy}"]`);
        return heading?.textContent?.trim() ?? card.getAttribute('aria-label')?.trim() ?? '';
      });
      expect(names.every((name) => name.length > 0)).toBe(true);
      expect(names.some((name) => /what the assistant knows about you/i.test(name))).toBe(true);
      expect(names.some((name) => /what the assistant remembers/i.test(name))).toBe(true);
    });

    it('contains the profile facts and the memory list inside cards, not loose on the page', async () => {
      const { root } = await render();

      const inACard = (selector: string) =>
        root.querySelector(`section.dm-card ${selector}, ${selector} section.dm-card`) !== null;
      expect(inACard('app-about-you')).toBe(true);
      expect(inACard('app-memory-list')).toBe(true);
    });
  });
});
