import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { AuditLogItem, CreateUserRequest, UserProfile } from '../../../shared/api/models';
import { AuditFilterFormComponent, AuditFilterValues } from './audit-filter-form.component';
import { AuditTableComponent } from './audit-table.component';
import { GrantView, GrantsEditorComponent } from './grants-editor.component';
import { UserCreateFormComponent } from './user-create-form.component';
import { RoleChange, UserTableComponent } from './user-table.component';

const HOSTILE = '<img src=x onerror="window.__pwned=true">';
const pwned = () => (window as unknown as Record<string, unknown>)['__pwned'];
afterEach(() => delete (window as unknown as Record<string, unknown>)['__pwned']);

const user = (id: string, name: string, role: UserProfile['role'] = 'Viewer'): UserProfile => ({
  id,
  email: `${name.toLowerCase().replace(/\W/g, '')}@example.test`,
  displayName: name,
  role,
  department: 'IT',
  language: 'en',
});

const change = (root: HTMLElement, selector: string, value: string) => {
  const select = root.querySelector(selector) as HTMLSelectElement;
  select.value = value;
  select.dispatchEvent(new Event('change'));
};

// ------------------------------------------------------------------------------------------------------------------- users

@Component({
  imports: [UserTableComponent],
  template: `<app-user-table
    [users]="users()"
    [currentUserId]="me()"
    [busyIds]="busy()"
    (roleChange)="changes.push($event)"
  />`,
})
class TableHost {
  readonly users = signal<UserProfile[]>([]);
  readonly me = signal<string | null>(null);
  readonly busy = signal<ReadonlySet<string>>(new Set());
  readonly changes: RoleChange[] = [];
}

async function renderTable(users: UserProfile[], me: string | null = null) {
  const fixture = TestBed.createComponent(TableHost);
  fixture.componentInstance.users.set(users);
  fixture.componentInstance.me.set(me);
  await fixture.whenStable();
  return { fixture, host: fixture.componentInstance, root: fixture.nativeElement as HTMLElement };
}

describe('UserTableComponent', () => {
  it('shows a hostile name as text and marks the signed-in user', async () => {
    const { root } = await renderTable([user('1', HOSTILE), user('2', 'Bob')], '2');

    expect(root.querySelector('tbody tr td')?.textContent).toContain(HOSTILE);
    expect(root.querySelector('img')).toBeNull();
    expect(pwned()).toBeUndefined();
    expect(root.querySelectorAll('tbody tr')[1].textContent).toContain('(you)');
    expect(root.querySelectorAll('tbody tr')[0].textContent).not.toContain('(you)');
  });

  describe('the look', () => {
    it('paints initials in an avatar that is not part of the text, so names read and copy as before', async () => {
      const { root } = await renderTable([user('1', 'Asha Admin'), user('2', 'bob')]);

      const avatars = Array.from(root.querySelectorAll('tbody .dm-avatar'));
      expect(avatars.map((a) => a.getAttribute('data-initials'))).toEqual(['AA', 'B']);
      expect(avatars.every((a) => a.getAttribute('aria-hidden') === 'true')).toBe(true);
      expect(avatars.every((a) => a.textContent === '')).toBe(true);
    });

    it('takes initials from the first two words, and copes with a blank or an astral-plane first letter', async () => {
      const { root } = await renderTable([
        user('1', '  priya  kumari  sharma '),
        user('2', '\u{1d56c}lice Cooper'),
        user('3', ' '),
      ]);

      expect(
        Array.from(root.querySelectorAll('tbody .dm-avatar')).map((a) =>
          a.getAttribute('data-initials'),
        ),
      ).toEqual(['PK', '\u{1d56c}C', '']);
    });

    it('colours the role chooser by role, and keeps the real select with its name', async () => {
      const { root } = await renderTable([
        user('1', 'Ada', 'Admin'),
        user('2', 'Mo', 'Manager'),
        user('3', 'Vi', 'Viewer'),
      ]);

      expect(
        Array.from(root.querySelectorAll('tbody .dm-pick')).map((p) =>
          p.getAttribute('data-level'),
        ),
      ).toEqual(['high', 'mid', 'low']);
      expect(root.querySelector('select[aria-label="Role of Ada"]')).not.toBeNull();
    });

    it('marks the row whose role is being saved, and only that one', async () => {
      const { host, fixture, root } = await renderTable([user('1', 'Ada'), user('2', 'Bob')]);
      expect(root.querySelectorAll('tbody tr.busy')).toHaveLength(0);

      host.busy.set(new Set(['2']));
      await fixture.whenStable();

      const rows = Array.from(root.querySelectorAll('tbody tr'));
      expect(rows.map((r) => r.classList.contains('busy'))).toEqual([false, true]);
      expect((rows[1].querySelector('select') as HTMLSelectElement).disabled).toBe(true);
    });

    it('staggers the rows by their place, capped so that a long page does not take seconds', async () => {
      const many = Array.from({ length: 20 }, (_, i) => user(String(i), `User ${i}`));
      const { root } = await renderTable(many);

      const places = Array.from(root.querySelectorAll<HTMLElement>('tbody tr')).map((r) =>
        r.style.getPropertyValue('--i'),
      );
      expect(places.slice(0, 3)).toEqual(['0', '1', '2']);
      expect(places[11]).toBe('11');
      expect(places.slice(12)).toEqual(Array(8).fill('12'));
    });

    it('shows the language as a tag, still as its code', async () => {
      const { root } = await renderTable([user('1', 'Ada')]);

      expect(root.querySelector('tbody .dm-chip')?.textContent?.trim()).toBe('en');
    });
  });

  it('hands a role choice up and puts the chooser back to what the server has', async () => {
    const { host, root } = await renderTable([user('2', 'Bob')]);

    change(root, 'select', 'Manager');

    expect(host.changes.map((c) => [c.user.id, c.role])).toEqual([['2', 'Manager']]);
    expect((root.querySelector('select') as HTMLSelectElement).value).toBe('Viewer');
  });

  it('says nothing when the same role is chosen, or a value that is not a role', async () => {
    const { host, root } = await renderTable([user('2', 'Bob')]);

    change(root, 'select', 'Viewer');
    change(root, 'select', 'Superuser');

    expect(host.changes).toEqual([]);
  });

  it('labels each chooser with the person and disables it while a change is running', async () => {
    const { host, root, fixture } = await renderTable([user('2', 'Bob')]);
    const select = root.querySelector('select') as HTMLSelectElement;
    expect(select.getAttribute('aria-label')).toBe('Role of Bob');

    host.busy.set(new Set(['2']));
    await fixture.whenStable();

    expect(select.disabled).toBe(true);
  });
});

@Component({
  imports: [UserCreateFormComponent],
  template: `<app-user-create-form
    [busy]="busy()"
    [error]="error()"
    (created)="sent.push($event)"
  />`,
})
class CreateHost {
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  readonly sent: CreateUserRequest[] = [];
}

async function renderCreate() {
  TestBed.configureTestingModule({});
  const fixture = TestBed.createComponent(CreateHost);
  await fixture.whenStable();
  const root = fixture.nativeElement as HTMLElement;
  const type = async (selector: string, value: string) => {
    const input = root.querySelector(selector) as HTMLInputElement;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    await fixture.whenStable();
  };
  const submit = async () => {
    (root.querySelector('button[type=submit]') as HTMLButtonElement).click();
    await fixture.whenStable();
  };
  return { fixture, host: fixture.componentInstance, root, type, submit };
}

describe('UserCreateFormComponent', () => {
  it('emits a trimmed, complete request for a valid form', async () => {
    const { host, type, submit } = await renderCreate();

    await type('input[type=email]', '  new@example.test ');
    await type('input[formcontrolname=displayName]', ' New Person ');
    await type('input[type=password]', 'a-long-passphrase-1A');
    await type('input[formcontrolname=department]', ' HR ');
    await submit();

    expect(host.sent).toEqual([
      {
        email: 'new@example.test',
        displayName: 'New Person',
        password: 'a-long-passphrase-1A',
        role: 'Viewer',
        department: 'HR',
        language: 'en',
      },
    ]);
  });

  it('shows only the role name in the closed Role field (the long sentence is in the list), and sends the chosen role', async () => {
    const { host, fixture, root, type, submit } = await renderCreate();
    const closed = () =>
      root.querySelector('.mat-mdc-select-value')?.textContent?.replace(/\s+/g, ' ').trim();
    expect(closed()).toBe('Viewer');

    (root.querySelector('mat-select') as HTMLElement).click();
    await fixture.whenStable();
    const options = Array.from(document.querySelectorAll<HTMLElement>('mat-option'));
    expect(options.map((o) => o.textContent?.trim())).toEqual([
      'Viewer (reads documents, asks questions)',
      'Manager (also uploads to folders with Write access)',
      'Admin (everything, including users and permissions)',
    ]);
    options[1].click();
    await fixture.whenStable();

    expect(closed()).toBe('Manager');
    await type('input[type=email]', 'm@example.test');
    await type('input[formcontrolname=displayName]', 'M');
    await type('input[type=password]', 'a-long-passphrase-1A');
    await submit();
    expect(host.sent[0].role).toBe('Manager');
  });

  it('sends nothing and says what is wrong for an empty form, a short password and a bad email', async () => {
    const { host, root, type, submit } = await renderCreate();

    await submit();
    expect(host.sent).toEqual([]);
    expect(root.textContent).toContain('Enter an email address.');
    expect(root.textContent).toContain('Enter a name.');
    expect(root.textContent).toContain('at least 12 characters');

    await type('input[type=email]', 'nope');
    await type('input[formcontrolname=displayName]', 'N');
    await type('input[type=password]', 'short');
    await submit();
    expect(host.sent).toEqual([]);
    expect(root.textContent).toContain('does not look like an email address');
  });

  it("asks the browser to treat the password as a NEW password (no autofill of the admin's own), and shows it as dots", async () => {
    const { root } = await renderCreate();
    const password = root.querySelector('input[type=password]') as HTMLInputElement;

    expect(password.autocomplete).toBe('new-password');
    expect(password.type).toBe('password');
  });

  it("does not send twice while busy, and shows the server's message", async () => {
    const { host, fixture, root, type } = await renderCreate();
    await type('input[type=email]', 'a@example.test');
    await type('input[formcontrolname=displayName]', 'A');
    await type('input[type=password]', 'a-long-passphrase-1A');

    host.busy.set(true);
    host.error.set('That email is already registered.');
    await fixture.whenStable();
    (root.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await fixture.whenStable();

    expect(host.sent).toEqual([]);
    expect(root.querySelector('[role=alert]')?.textContent).toContain('already registered');
  });

  it('empties the password (and everything else) when asked to reset', async () => {
    const { fixture, root, type } = await renderCreate();
    await type('input[type=password]', 'a-long-passphrase-1A');
    const form = fixture.debugElement.children[0].componentInstance as UserCreateFormComponent;

    form.reset();
    await fixture.whenStable();

    expect((root.querySelector('input[type=password]') as HTMLInputElement).value).toBe('');
  });
});

// ------------------------------------------------------------------------------------------------------------- permissions

@Component({
  imports: [GrantsEditorComponent],
  template: `<app-grants-editor
    [rows]="rows()"
    [addable]="addable()"
    (added)="added.push($event)"
    (accessChange)="changed.push($event)"
    (removed)="removed.push($event)"
  />`,
})
class GrantsHost {
  readonly rows = signal<GrantView[]>([]);
  readonly addable = signal<UserProfile[]>([]);
  readonly added: { userId: string; access: string }[] = [];
  readonly changed: { userId: string; access: string }[] = [];
  readonly removed: string[] = [];
}

async function renderGrants(rows: GrantView[], addable: UserProfile[] = []) {
  const fixture = TestBed.createComponent(GrantsHost);
  fixture.componentInstance.rows.set(rows);
  fixture.componentInstance.addable.set(addable);
  await fixture.whenStable();
  return { fixture, host: fixture.componentInstance, root: fixture.nativeElement as HTMLElement };
}

describe('GrantsEditorComponent', () => {
  const row = (id: string, name: string, access: 'Read' | 'Write'): GrantView => ({
    userId: id,
    email: `${name}@example.test`,
    displayName: name,
    access,
  });

  it('lists who has access as text, with the access level chosen', async () => {
    const { root } = await renderGrants([row('1', HOSTILE, 'Write'), row('2', 'Bob', 'Read')]);

    expect(root.querySelector('tbody td')?.textContent).toContain(HOSTILE);
    expect(root.querySelector('img')).toBeNull();
    expect(pwned()).toBeUndefined();
    const selects = Array.from(root.querySelectorAll('tbody select')) as HTMLSelectElement[];
    expect(selects.map((s) => s.value)).toEqual(['Write', 'Read']);
  });

  it('hands up a changed level and a removal, naming the person in the labels', async () => {
    const { host, root } = await renderGrants([row('2', 'Bob', 'Read')]);

    change(root, 'tbody select', 'Write');
    (root.querySelector('tbody button') as HTMLButtonElement).click();

    expect(host.changed).toEqual([{ userId: '2', access: 'Write' }]);
    expect(host.removed).toEqual(['2']);
    expect(
      (root.querySelector('tbody button') as HTMLButtonElement).getAttribute('aria-label'),
    ).toBe('Remove access of Bob');
  });

  it('says so when nobody has access (and that an Admin always does)', async () => {
    const { root } = await renderGrants([]);

    expect(root.textContent).toContain('Nobody has been given access');
    expect(root.textContent).toContain('an Admin always can');
  });

  it('adds a chosen person at the chosen level, only once a person is chosen', async () => {
    const { host, root, fixture } = await renderGrants([], [user('7', 'Cy')]);
    const add = () => root.querySelector('.add button') as HTMLButtonElement;
    expect(add().disabled).toBe(true);

    change(root, '#grant-user', '7');
    change(root, '#grant-level', 'Write');
    await fixture.whenStable();
    expect(add().disabled).toBe(false);
    add().click();
    await fixture.whenStable();

    expect(host.added).toEqual([{ userId: '7', access: 'Write' }]);
    expect(add().disabled).toBe(true); // ready for the next one
  });

  it('offers no "add" when everybody already has a grant', async () => {
    const { root } = await renderGrants([row('1', 'Ada', 'Read')], []);

    expect(root.querySelector('.add')).toBeNull();
  });
});

// ---------------------------------------------------------------------------------------------------------------- audit

const entry = (over: Partial<AuditLogItem> = {}): AuditLogItem => ({
  id: 'e1',
  occurredAt: '2026-11-17T10:00:00Z',
  userId: 'u1',
  action: 'chat.message',
  outcome: 'Success',
  resourceType: 'Chat',
  resourceId: 'c1',
  correlationId: null,
  details: null,
  ...over,
});

@Component({
  imports: [AuditTableComponent],
  template: `<app-audit-table [items]="items()" [names]="names()" />`,
})
class AuditHost {
  readonly items = signal<AuditLogItem[]>([]);
  readonly names = signal<ReadonlyMap<string, string>>(new Map([['u1', 'Ada']]));
}

async function renderAudit(items: AuditLogItem[]) {
  const fixture = TestBed.createComponent(AuditHost);
  fixture.componentInstance.items.set(items);
  await fixture.whenStable();
  return { root: fixture.nativeElement as HTMLElement };
}

describe('AuditTableComponent', () => {
  it('names the person when known, shows the id when not, and says when nobody was signed in', async () => {
    const { root } = await renderAudit([
      entry(),
      entry({ id: 'e2', userId: 'u-unknown' }),
      entry({ id: 'e3', userId: null, action: 'auth.login_failed', outcome: 'Failure' }),
    ]);
    const who = Array.from(root.querySelectorAll('tbody tr')).map((tr) =>
      tr.querySelectorAll('td')[1].textContent?.trim(),
    );

    expect(who).toEqual(['Ada', 'u-unknown', 'not signed in']);
  });

  it('shows server text (action, details, resource) as text only', async () => {
    const { root } = await renderAudit([
      entry({ action: HOSTILE, details: HOSTILE, resourceId: HOSTILE }),
    ]);

    expect(root.querySelector('tbody')?.textContent).toContain(HOSTILE);
    expect(root.querySelector('tbody img')).toBeNull();
    expect(pwned()).toBeUndefined();
  });

  it('summarises an AI turn from ids, counts, flags and timings', async () => {
    const { root } = await renderAudit([
      entry({
        intent: 'document_question',
        model: 'gemini',
        tokensIn: 120,
        tokensOut: 80,
        latencyMs: 940,
        sourcesJson: '["d1","d2","d3"]',
        guardrailFlags: 'input_injection_suspected',
      }),
    ]);

    expect(root.querySelectorAll('tbody td')[5].textContent).toBe(
      'document_question · gemini · 120 in, 80 out · 940 ms · 3 sources · flags: input_injection_suspected',
    );
  });

  it('shows nothing for a row that is not an AI turn, and tolerates a sources value it cannot read', async () => {
    const { root } = await renderAudit([
      entry(),
      entry({ id: 'e2', sourcesJson: 'not json' }),
      entry({ id: 'e3', sourcesJson: '{"a":1}' }),
    ]);

    expect(
      Array.from(root.querySelectorAll('tbody tr')).map(
        (tr) => tr.querySelectorAll('td')[5].textContent,
      ),
    ).toEqual(['', '', '']);
  });

  it('says a single source is a source', async () => {
    const { root } = await renderAudit([entry({ sourcesJson: '["d1"]' })]);

    expect(root.querySelectorAll('tbody td')[5].textContent).toBe('1 source');
  });

  it('marks the outcome in words', async () => {
    const { root } = await renderAudit([entry({ outcome: 'Denied' })]);

    expect(root.querySelectorAll('tbody td')[3].textContent).toBe('Denied');
  });

  describe('tool calls (M6 A2)', () => {
    const about = (root: HTMLElement, row = 0) =>
      root.querySelectorAll('tbody tr')[row].querySelectorAll('td')[4];

    it('lists the tool, the outcome and the duration of each call in the row details', async () => {
      const { root } = await renderAudit([
        entry({
          action: 'tool.called',
          toolCallsJson:
            '[{"tool":"search_files","outcome":"ok","ms":12,"args":{"nameQuery":12}},{"tool":"get_audit_stats","outcome":"denied","ms":3}]',
        }),
      ]);

      const items = Array.from(about(root).querySelectorAll('.tool-calls li')).map((li) =>
        li.textContent?.replace(/\s+/g, ' ').trim(),
      );
      expect(items).toEqual(['search_files · ok · 12 ms', 'get_audit_stats · denied · 3 ms']);
      expect(about(root).querySelector('.tool-calls')?.getAttribute('aria-label')).toBe(
        'Tool calls',
      );
      expect(about(root).textContent).not.toContain('nameQuery');
    });

    it('lists the tools of a chat turn, which have a status and no duration', async () => {
      const { root } = await renderAudit([
        entry({ toolCallsJson: '[{"tool":"list_my_folders","status":"ok"}]' }),
      ]);

      expect(about(root).querySelector('.tool-calls li')?.textContent?.trim()).toBe(
        'list_my_folders · ok',
      );
    });

    it('keeps the details text next to the tool calls', async () => {
      const { root } = await renderAudit([
        entry({
          details: 'tool=search_files',
          toolCallsJson: '[{"tool":"search_files","outcome":"ok","ms":1}]',
        }),
      ]);

      expect(about(root).querySelector('.details')?.textContent).toContain('tool=search_files');
      expect(about(root).querySelectorAll('.tool-calls li')).toHaveLength(1);
    });

    it('looks as before for a row without tool calls (missing, null, empty)', async () => {
      const { root } = await renderAudit([
        entry({ details: 'x' }),
        entry({ id: 'e2', toolCallsJson: null }),
        entry({ id: 'e3', toolCallsJson: '' }),
        entry({ id: 'e4', toolCallsJson: '[]' }),
      ]);

      expect(root.querySelector('.tool-calls')).toBeNull();
      expect(root.querySelector('.tool-calls-unreadable')).toBeNull();
    });

    it('says the tool calls are unreadable for a malformed or oversized value, and the table still renders', async () => {
      const { root } = await renderAudit([
        entry({ toolCallsJson: '[{"tool":' }),
        entry({ id: 'e2', action: 'auth.login', toolCallsJson: '{"not":"an array"}' }),
        entry({ id: 'e3', action: 'chat.message', toolCallsJson: 'x'.repeat(100_000) }),
      ]);

      expect(root.querySelectorAll('tbody tr')).toHaveLength(3);
      expect(root.querySelectorAll('.tool-calls-unreadable')).toHaveLength(3);
      expect(about(root, 0).textContent).toContain('Tool calls: unreadable');
      expect(root.querySelector('.tool-calls')).toBeNull();
    });

    it('shows hostile values as nothing but a fixed word, and never raw argument text', async () => {
      const { root } = await renderAudit([
        entry({
          toolCallsJson: JSON.stringify([
            { tool: HOSTILE, outcome: HOSTILE, ms: 1, args: { q: HOSTILE } },
          ]),
        }),
      ]);

      expect(root.querySelector('tbody img')).toBeNull();
      expect(root.querySelector('tbody')?.textContent).not.toContain('onerror');
      expect(
        about(root).querySelector('.tool-calls li')?.textContent?.replace(/\s+/g, ' ').trim(),
      ).toBe('unknown tool · unknown · 1 ms');
      expect(pwned()).toBeUndefined();
    });

    it('says how many more calls there are when the list is long', async () => {
      const calls = Array.from({ length: 15 }, () => ({
        tool: 'search_files',
        outcome: 'ok',
        ms: 1,
      }));
      const { root } = await renderAudit([entry({ toolCallsJson: JSON.stringify(calls) })]);

      expect(about(root).querySelectorAll('.tool-calls li')).toHaveLength(12);
      expect(about(root).textContent).toContain('+3 more');
    });
  });
});

@Component({
  imports: [AuditFilterFormComponent],
  template: `<app-audit-filter-form [users]="users" (applied)="applied.push($event)" />`,
})
class FilterHost {
  readonly users = [user('u1', 'Ada'), user('u2', 'Bob')];
  readonly applied: AuditFilterValues[] = [];
}

describe('AuditFilterFormComponent', () => {
  async function render() {
    TestBed.configureTestingModule({});
    const fixture = TestBed.createComponent(FilterHost);
    await fixture.whenStable();
    return { fixture, host: fixture.componentInstance, root: fixture.nativeElement as HTMLElement };
  }

  it('offers everybody and each person, and applies what was entered', async () => {
    const { host, fixture, root } = await render();
    expect(
      Array.from(root.querySelectorAll('#audit-user option')).map((o) => o.textContent?.trim()),
    ).toEqual(['Everybody', 'Ada', 'Bob']);

    change(root, '#audit-user', 'u2');
    const action = root.querySelector('input[formcontrolname=action]') as HTMLInputElement;
    action.value = 'auth.';
    action.dispatchEvent(new Event('input'));
    const from = root.querySelector('input[formcontrolname=fromDay]') as HTMLInputElement;
    from.value = '2026-11-01';
    from.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    (root.querySelector('button[type=submit]') as HTMLButtonElement).click();

    expect(host.applied).toEqual([
      { userId: 'u2', action: 'auth.', fromDay: '2026-11-01', toDay: '' },
    ]);
  });

  it('clears the filters and applies the empty set', async () => {
    const { host, fixture, root } = await render();
    change(root, '#audit-user', 'u1');
    await fixture.whenStable();

    (
      Array.from(root.querySelectorAll('button')).find((b) =>
        b.textContent?.includes('Clear'),
      ) as HTMLButtonElement
    ).click();

    expect(host.applied).toEqual([{ userId: '', action: '', fromDay: '', toDay: '' }]);
  });
});
