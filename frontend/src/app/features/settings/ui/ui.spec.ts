import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { Role } from '../../../shared/api/models';
import { AboutYouComponent } from './about-you.component';
import { MemoryListComponent } from './memory-list.component';

const HOSTILE = '<img src=x onerror="window.__pwned=true"> prefers tables';

/** One memory as `GET /api/me/memories` sends it. Local on purpose: the generated model does not exist yet when this spec is written. */
interface MemoryRow {
  id: string;
  text: string;
  createdAt: string;
}
const memory = (id: string, text: string, createdAt = '2026-06-15T12:00:00Z'): MemoryRow => ({
  id,
  text,
  createdAt,
});

@Component({
  imports: [MemoryListComponent],
  template: `<app-memory-list
    [memories]="memories()"
    [removingId]="removingId()"
    (remove)="removed.push($event)"
  />`,
})
class ListHost {
  readonly memories = signal<MemoryRow[]>([]);
  readonly removingId = signal<string | null>(null);
  readonly removed: string[] = [];
}

async function renderList(memories: MemoryRow[]) {
  const fixture = TestBed.createComponent(ListHost);
  fixture.componentInstance.memories.set(memories);
  await fixture.whenStable();
  return { fixture, host: fixture.componentInstance, root: fixture.nativeElement as HTMLElement };
}

const rowsOf = (root: HTMLElement) => Array.from(root.querySelectorAll('app-memory-list li'));
const buttonsOf = (root: HTMLElement) =>
  Array.from(root.querySelectorAll<HTMLButtonElement>('app-memory-list li button'));

describe('MemoryListComponent', () => {
  afterEach(() => delete (window as unknown as Record<string, unknown>)['__pwned']);

  it('shows each memory with its text and the date it was saved, in the order it was given (oldest first)', async () => {
    const { root } = await renderList([
      memory('m1', 'Prefers short answers', '2026-06-15T12:00:00Z'),
      memory('m2', 'Works in the Pune office', '2026-07-15T12:00:00Z'),
    ]);

    const rows = rowsOf(root);
    expect(rows).toHaveLength(2);
    expect(rows[0].textContent).toContain('Prefers short answers');
    expect(rows[1].textContent).toContain('Works in the Pune office');
    // The date is a real <time>, and is shown in words a person can read (month and year), not as the raw timestamp.
    const time = rows[0].querySelector('time');
    expect(time?.getAttribute('datetime')).toBe('2026-06-15T12:00:00Z');
    expect(time?.textContent).toMatch(/Jun/);
    expect(time?.textContent).toMatch(/2026/);
    expect(time?.textContent).not.toContain('T12:00');
    expect(rows[1].querySelector('time')?.textContent).toMatch(/Jul/);
  });

  it('shows a hostile memory as text and runs nothing (a memory is what a person typed into the chat)', async () => {
    const { root } = await renderList([memory('m1', HOSTILE)]);

    expect(rowsOf(root)[0].textContent).toContain(HOSTILE);
    expect(root.querySelector('img')).toBeNull();
    expect((window as unknown as Record<string, unknown>)['__pwned']).toBeUndefined();
  });

  it('is a named list, so a screen reader announces what it is and how many there are', async () => {
    const { root } = await renderList([memory('m1', 'One'), memory('m2', 'Two')]);

    const list = root.querySelector('app-memory-list ul');
    expect(list?.getAttribute('aria-label')?.trim()).toBeTruthy();
  });

  it('gives each memory one real delete button whose name says which memory it deletes', async () => {
    const { root } = await renderList([
      memory('m1', 'Prefers short answers'),
      memory('m2', 'Works in the Pune office'),
    ]);

    for (const row of rowsOf(root)) {
      expect(row.querySelectorAll('button')).toHaveLength(1);
    }
    const buttons = buttonsOf(root);
    expect(buttons.every((b) => b.type === 'button')).toBe(true);
    expect(buttons.every((b) => b.tabIndex >= 0)).toBe(true); // reachable with the keyboard
    expect(buttons[0].getAttribute('aria-label')).toMatch(/^Delete/);
    expect(buttons[0].getAttribute('aria-label')).toContain('Prefers short answers');
    expect(buttons[1].getAttribute('aria-label')).toContain('Works in the Pune office');
    expect(buttons[0].textContent).toContain('Delete'); // and the visible word agrees with the name
  });

  it('puts a hostile memory in the delete button’s name as text', async () => {
    const { root } = await renderList([memory('m1', HOSTILE)]);

    expect(buttonsOf(root)[0].getAttribute('aria-label')).toContain(HOSTILE);
    expect(root.querySelector('img')).toBeNull();
  });

  it('says which memory to delete by emitting its id, and nothing else, when its button is pressed', async () => {
    const { host, root, fixture } = await renderList([
      memory('m1', 'Prefers short answers'),
      memory('m2', 'Works in the Pune office'),
    ]);

    buttonsOf(root)[1].click();
    await fixture.whenStable();

    expect(host.removed).toEqual(['m2']);
  });

  it('does not emit anything when the text of a memory is pressed', async () => {
    const { host, root, fixture } = await renderList([memory('m1', 'Prefers short answers')]);

    (rowsOf(root)[0] as HTMLElement).click();
    await fixture.whenStable();

    expect(host.removed).toEqual([]);
  });

  it('disables the button of the memory that is being removed', async () => {
    const { host, root, fixture } = await renderList([
      memory('m1', 'One'),
      memory('m2', 'Two'),
      memory('m3', 'Three'),
    ]);
    expect(buttonsOf(root).map((b) => b.disabled)).toEqual([false, false, false]);

    host.removingId.set('m2');
    await fixture.whenStable();

    expect(buttonsOf(root)[1].disabled).toBe(true);
  });

  it('does not emit when the button of the memory being removed is pressed anyway', async () => {
    const { host, root, fixture } = await renderList([memory('m1', 'One')]);
    host.removingId.set('m1');
    await fixture.whenStable();

    buttonsOf(root)[0].click(); // a disabled button does not click, whatever a script does
    await fixture.whenStable();

    expect(host.removed).toEqual([]);
  });

  it('follows the list: a memory that is gone from the input is gone from the screen', async () => {
    const { host, root, fixture } = await renderList([memory('m1', 'One'), memory('m2', 'Two')]);

    host.memories.set([memory('m2', 'Two')]);
    await fixture.whenStable();

    expect(rowsOf(root)).toHaveLength(1);
    expect(rowsOf(root)[0].textContent).toContain('Two');
  });
});

@Component({
  imports: [AboutYouComponent],
  template: `<app-about-you
    [name]="name()"
    [role]="role()"
    [department]="department()"
    [language]="language()"
  />`,
})
class AboutHost {
  readonly name = signal('Ada Lovelace');
  readonly role = signal<Role>('Manager');
  readonly department = signal('Compliance');
  readonly language = signal('en');
}

async function renderAbout(set: (host: AboutHost) => void = () => undefined) {
  const fixture = TestBed.createComponent(AboutHost);
  set(fixture.componentInstance);
  await fixture.whenStable();
  return { fixture, host: fixture.componentInstance, root: fixture.nativeElement as HTMLElement };
}

/** The facts as [label, value] pairs: a description list, which is what a screen reader reads as "Name: Ada Lovelace". */
const factsOf = (root: HTMLElement) =>
  Array.from(root.querySelectorAll('app-about-you dt')).map((term) => [
    term.textContent?.trim(),
    term.nextElementSibling?.textContent?.trim(),
  ]);

describe('AboutYouComponent', () => {
  afterEach(() => delete (window as unknown as Record<string, unknown>)['__pwned']);

  it('shows the name, role, department and language as facts, in that order', async () => {
    const { root } = await renderAbout();

    expect(factsOf(root)).toEqual([
      ['Name', 'Ada Lovelace'],
      ['Role', 'Manager'],
      ['Department', 'Compliance'],
      ['Language', 'English'],
    ]);
    expect(root.querySelectorAll('app-about-you dl')).toHaveLength(1);
  });

  it.each(['', '   '])(
    'says "No department" for a department of %j, not a blank',
    async (blank) => {
      const { root } = await renderAbout((host) => host.department.set(blank));

      expect(factsOf(root)[2]).toEqual(['Department', 'No department']);
    },
  );

  it('shows the department when there is one', async () => {
    const { root } = await renderAbout((host) => host.department.set('Legal'));

    expect(factsOf(root)[2]).toEqual(['Department', 'Legal']);
  });

  it.each([
    ['en', 'English'],
    ['hi', 'Hindi'],
  ])('writes the language code %s as the language’s name, %s', async (code, name) => {
    const { root } = await renderAbout((host) => host.language.set(code));

    expect(factsOf(root)[3]).toEqual(['Language', name]);
  });

  it('shows a language code it does not know as it is, never a blank', async () => {
    const { root } = await renderAbout((host) => host.language.set('fr'));

    expect(factsOf(root)[3]?.[1]).toMatch(/fr/i);
  });

  it.each<Role>(['Admin', 'Manager', 'Viewer'])('shows the role %s', async (role) => {
    const { root } = await renderAbout((host) => host.role.set(role));

    expect(factsOf(root)[1]).toEqual(['Role', role]);
  });

  it('shows a hostile display name as text and runs nothing', async () => {
    const { root } = await renderAbout((host) => host.name.set(HOSTILE));

    expect(factsOf(root)[0]?.[1]).toBe(HOSTILE);
    expect(root.querySelector('img')).toBeNull();
    expect((window as unknown as Record<string, unknown>)['__pwned']).toBeUndefined();
  });

  it('shows only those four facts: it has no way to show an e-mail address', async () => {
    const { root } = await renderAbout();

    expect(factsOf(root)).toHaveLength(4);
    expect(root.textContent).not.toContain('@');
    expect(root.querySelector('a[href^="mailto:"]')).toBeNull();
  });

  it('follows the inputs when the profile changes', async () => {
    const { host, root, fixture } = await renderAbout();

    host.name.set('Grace Hopper');
    host.language.set('hi');
    await fixture.whenStable();

    expect(factsOf(root)[0]).toEqual(['Name', 'Grace Hopper']);
    expect(factsOf(root)[3]).toEqual(['Language', 'Hindi']);
  });
});
