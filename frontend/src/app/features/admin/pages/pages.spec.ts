import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { MatDialog } from '@angular/material/dialog';
import { provideRouter } from '@angular/router';
import { AuthSession } from '../../../core/auth/auth-session';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import type { FolderGrantEntry, UserProfile } from '../../../shared/api/models';
import { AuditPage } from './audit.page';
import { PermissionsPage } from './permissions.page';
import { UsersPage } from './users.page';

const user = (id: string, name: string, role: UserProfile['role'] = 'Viewer'): UserProfile => ({
  id,
  email: `${name.toLowerCase()}@example.test`,
  displayName: name,
  role,
  department: 'IT',
  language: 'en',
});
const paged = <T>(items: T[], totalCount = items.length) => ({
  items,
  page: 1,
  pageSize: 50,
  totalCount,
});
const isUsers = (r: { url: string; method: string }) =>
  r.url === '/api/admin/users' && r.method === 'GET';

let controller: HttpTestingController | null = null;

function configure() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      provideRouter([]),
    ],
  });
  controller = TestBed.inject(HttpTestingController);
  vi.spyOn(console, 'warn').mockImplementation(() => undefined);
  return controller;
}

function signInAs(me: UserProfile): void {
  TestBed.inject(AuthSession).login(me.email, 'pw').subscribe();
  controller
    ?.expectOne('/api/auth/login')
    .flush({ accessToken: 't', tokenType: 'Bearer', expiresIn: 900, user: me });
}

afterEach(() => {
  try {
    controller?.verify();
  } finally {
    controller = null;
    TestBed.inject(MatDialog).closeAll();
    TestBed.resetTestingModule();
  }
});

const clickDialog = (index: number) =>
  (document.querySelectorAll('mat-dialog-actions button')[index] as HTMLButtonElement).click();

// ------------------------------------------------------------------------------------------------------------------ users

describe('UsersPage', () => {
  async function render(users: UserProfile[], me: UserProfile = user('1', 'Ada', 'Admin')) {
    const http = configure();
    signInAs(me);
    const fixture = TestBed.createComponent(UsersPage);
    fixture.detectChanges();
    http.expectOne(isUsers).flush(paged(users));
    await fixture.whenStable();
    return { fixture, http, root: fixture.nativeElement as HTMLElement };
  }

  const choose = (root: HTMLElement, who: string, role: string) => {
    const select = root.querySelector(`select[aria-label="Role of ${who}"]`) as HTMLSelectElement;
    select.value = role;
    select.dispatchEvent(new Event('change'));
  };

  it('lists the users', async () => {
    const { root } = await render([user('1', 'Ada', 'Admin'), user('2', 'Bob')]);

    expect(
      Array.from(root.querySelectorAll('app-user-table tbody tr')).map((tr) =>
        tr.querySelectorAll('td')[0].textContent?.trim(),
      ),
    ).toEqual(['Ada (you)', 'Bob']);
  });

  it('counts the accounts by role, with a bar for each share', async () => {
    const { root } = await render([
      user('1', 'Ada', 'Admin'),
      user('2', 'Bob'),
      user('3', 'Cy'),
      user('4', 'Di', 'Manager'),
    ]);

    const stats = Array.from(root.querySelectorAll('.dm-stat')).map((s) => [
      s.querySelector('.dm-caption')?.textContent?.trim(),
      s.querySelector('b')?.textContent?.trim(),
      s.querySelector<HTMLElement>('.dm-bar i')?.style.getPropertyValue('--share'),
    ]);
    expect(stats).toEqual([
      ['Admins', '1', '25'],
      ['Managers', '1', '25'],
      ['Viewers', '2', '50'],
    ]);
    expect(root.querySelector('.dm-stats')?.getAttribute('aria-label')).toBe('Accounts by role');
    expect(root.querySelector('.dm-stat .dm-bar')?.getAttribute('aria-hidden')).toBe('true');
  });

  it('puts the list and the form in cards, with the heading the form is named by', async () => {
    const { root } = await render([user('1', 'Ada', 'Admin')]);

    expect(root.querySelectorAll('.dm-card')).toHaveLength(2);
    expect(root.querySelector('h1')?.textContent).toBe('Users');
    expect(root.querySelector('.create')?.getAttribute('aria-labelledby')).toBe('new-user');
    expect(root.querySelector('#new-user')?.textContent).toBe('New user');
    expect(root.querySelector('.list app-user-table')).not.toBeNull();
    expect(root.querySelector('.create app-user-create-form')).not.toBeNull();
  });

  it('asks before changing a role, warning that the person is signed out, and changes it only after a yes', async () => {
    const { fixture, http, root } = await render([user('1', 'Ada', 'Admin'), user('2', 'Bob')]);

    choose(root, 'Bob', 'Manager');
    await fixture.whenStable();
    expect(document.querySelector('[mat-dialog-title]')?.textContent).toContain(
      'Make Bob a Manager?',
    );
    expect(document.querySelector('mat-dialog-content')?.textContent).toContain(
      'signed out of every session',
    );
    http.expectNone((r) => r.method === 'PUT');

    clickDialog(1);
    const request = await vi.waitFor(() =>
      http.expectOne((r) => r.method === 'PUT' && r.url === '/api/admin/users/2/role'),
    );
    expect(request.request.body).toEqual({ role: 'Manager' });
    request.flush(null, { status: 204, statusText: 'No Content' });
    await fixture.whenStable();

    expect(
      (root.querySelector('select[aria-label="Role of Bob"]') as HTMLSelectElement).value,
    ).toBe('Manager');
  });

  it('changes nothing when the Admin says no', async () => {
    const { fixture, http, root } = await render([user('1', 'Ada', 'Admin'), user('2', 'Bob')]);

    choose(root, 'Bob', 'Admin');
    await fixture.whenStable();
    clickDialog(0);
    await new Promise((resolve) => setTimeout(resolve, 50));

    http.expectNone((r) => r.method === 'PUT');
    expect(
      (root.querySelector('select[aria-label="Role of Bob"]') as HTMLSelectElement).value,
    ).toBe('Viewer');
  });

  it('warns the Admin when it is their own account', async () => {
    const { fixture, root } = await render([user('1', 'Ada', 'Admin')]);

    choose(root, 'Ada', 'Viewer');
    await fixture.whenStable();

    expect(document.querySelector('mat-dialog-content')?.textContent).toContain(
      'This is your own account. You will be signed out at once',
    );
  });

  it('shows the server message when a role change is refused', async () => {
    const { fixture, http, root } = await render([
      user('1', 'Ada', 'Admin'),
      user('2', 'Bob', 'Admin'),
    ]);

    choose(root, 'Bob', 'Viewer');
    await fixture.whenStable();
    clickDialog(1);
    const request = await vi.waitFor(() => http.expectOne((r) => r.method === 'PUT'));
    request.flush(
      { detail: 'That change conflicts with another one. Reload and try again.' },
      { status: 409, statusText: 'Conflict' },
    );
    await fixture.whenStable();

    expect(root.querySelector('[role=alert]')?.textContent).toContain('conflicts with another one');
    expect(
      (root.querySelector('select[aria-label="Role of Bob"]') as HTMLSelectElement).value,
    ).toBe('Admin');
  });

  it('creates a user, clears the password from the form and reloads the list', async () => {
    const { fixture, http, root } = await render([user('1', 'Ada', 'Admin')]);
    const type = (selector: string, value: string) => {
      const input = root.querySelector(selector) as HTMLInputElement;
      input.value = value;
      input.dispatchEvent(new Event('input'));
    };

    type('input[type=email]', 'new@example.test');
    type('input[formcontrolname=displayName]', 'New');
    type('input[type=password]', 'a-long-passphrase-1A');
    (root.querySelector('app-user-create-form button[type=submit]') as HTMLButtonElement).click();
    await fixture.whenStable();
    http
      .expectOne((r) => r.method === 'POST' && r.url === '/api/admin/users')
      .flush(user('3', 'New'), { status: 201, statusText: 'Created' });
    http.expectOne(isUsers).flush(paged([user('1', 'Ada', 'Admin'), user('3', 'New')]));
    await fixture.whenStable();

    expect((root.querySelector('input[type=password]') as HTMLInputElement).value).toBe('');
    expect(root.querySelectorAll('app-user-table tbody tr')).toHaveLength(2);
  });

  it('shows the server message when the list is refused', async () => {
    const http = configure();
    signInAs(user('1', 'Ada', 'Admin'));
    const fixture = TestBed.createComponent(UsersPage);
    fixture.detectChanges();
    http.expectOne(isUsers).flush(null, { status: 403, statusText: 'Forbidden' });
    await fixture.whenStable();

    expect(
      (fixture.nativeElement as HTMLElement).querySelector('[role=alert]')?.textContent,
    ).toContain('You do not have permission');
  });
});

// ------------------------------------------------------------------------------------------------------------- permissions

describe('PermissionsPage', () => {
  it('counts the people with access once a folder is chosen, and shows no counts before', async () => {
    const { root, pick } = await render();
    expect(root.querySelector('.dm-stats')).toBeNull();

    await pick('f1');

    const tiles = Array.from(root.querySelectorAll('.dm-stat')).map((tile) => [
      tile.querySelector('.dm-caption')?.textContent?.trim(),
      tile.querySelector('b')?.textContent?.trim(),
      tile.querySelector<HTMLElement>('.dm-bar i')?.style.getPropertyValue('--share'),
    ]);
    expect(tiles).toEqual([
      ['With access', '1', '100'],
      ['Read', '0', '0'],
      ['Write', '1', '100'],
    ]);
  });

  it('draws Write as the strong access pill, and says "unsaved" with a pulsing marker once something changes', async () => {
    const { fixture, root, pick } = await render();
    await pick('f1');
    expect(root.querySelector('app-grants-editor .dm-pick')?.getAttribute('data-level')).toBe(
      'high',
    );
    expect(root.querySelector('.state')).toBeNull();

    (root.querySelector('app-grants-editor tbody button') as HTMLButtonElement).click(); // Remove Ada
    await fixture.whenStable();

    const state = root.querySelector('.bar .state.dirty') as HTMLElement;
    expect(state.textContent).toContain('unsaved changes');
    expect(state.getAttribute('role')).toBe('status');
    expect(root.querySelector('.dm-stat b')?.textContent?.trim()).toBe('0'); // the tiles follow the draft
  });

  const grants: FolderGrantEntry[] = [
    {
      userId: 'u1',
      email: 'ada@example.test',
      displayName: 'Ada',
      role: 'Manager',
      access: 'Write',
    },
  ];

  async function render() {
    const http = configure();
    const fixture = TestBed.createComponent(PermissionsPage);
    fixture.detectChanges();
    http
      .expectOne('/api/folders')
      .flush([{ id: 'f1', name: 'Circulars', description: '', canWrite: true }]);
    http.expectOne(isUsers).flush(paged([user('u1', 'Ada'), user('u2', 'Bob')]));
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;
    const pick = async (id: string, response: FolderGrantEntry[] = grants) => {
      const select = root.querySelector('#folder') as HTMLSelectElement;
      select.value = id;
      select.dispatchEvent(new Event('change'));
      http.expectOne(`/api/folders/${id}/permissions`).flush(response);
      await fixture.whenStable();
    };
    return { fixture, http, root, pick };
  }

  const saveButton = (root: HTMLElement) => root.querySelector('.bar button') as HTMLButtonElement;
  /** A save first reads the folder's grants again; answer that as "nobody changed anything". */
  const answerRead = async (http: HttpTestingController) => {
    const read = await vi.waitFor(() =>
      http.expectOne((r) => r.method === 'GET' && r.url === '/api/folders/f1/permissions'),
    );
    read.flush(grants);
  };

  it('shows the grants of the chosen folder and nothing to save yet', async () => {
    const { root, pick } = await render();

    expect(root.querySelector('app-grants-editor')).toBeNull();
    await pick('f1');

    expect(root.querySelector('app-grants-editor tbody td')?.textContent).toContain('Ada');
    expect(saveButton(root).disabled).toBe(true);
  });

  it('shows unsaved changes, then saves the whole set and says so', async () => {
    const { fixture, http, root, pick } = await render();
    await pick('f1');

    const user = root.querySelector('#grant-user') as HTMLSelectElement;
    user.value = 'u2';
    user.dispatchEvent(new Event('change'));
    await fixture.whenStable();
    (root.querySelector('.add button') as HTMLButtonElement).click();
    await fixture.whenStable();
    expect(root.querySelector('[role=status]')?.textContent).toContain('unsaved changes');

    saveButton(root).click();
    await answerRead(http);
    const put = http.expectOne(
      (r) => r.method === 'PUT' && r.url === '/api/folders/f1/permissions',
    );
    expect(put.request.body).toEqual({
      grants: [
        { userId: 'u1', access: 'Write' },
        { userId: 'u2', access: 'Read' },
      ],
    });
    put.flush(null, { status: 204, statusText: 'No Content' });
    await fixture.whenStable();

    expect(root.querySelector('[role=status]')?.textContent).toContain('Saved');
    expect(saveButton(root).disabled).toBe(true);
  });

  it("asks before taking everybody's access away, and sends the empty set only after a yes", async () => {
    const { fixture, http, root, pick } = await render();
    await pick('f1');

    (root.querySelector('app-grants-editor tbody button') as HTMLButtonElement).click(); // Remove Ada
    await fixture.whenStable();
    saveButton(root).click();
    await fixture.whenStable();
    expect(document.querySelector('[mat-dialog-title]')?.textContent).toContain('Remove everybody');
    http.expectNone((r) => r.method === 'PUT');

    clickDialog(1);
    await answerRead(http);
    const put = await vi.waitFor(() => http.expectOne((r) => r.method === 'PUT'));
    expect(put.request.body).toEqual({ grants: [] });
    put.flush(null, { status: 204, statusText: 'No Content' });
  });

  it('puts the grants back with Discard', async () => {
    const { fixture, root, pick } = await render();
    await pick('f1');
    (root.querySelector('app-grants-editor tbody button') as HTMLButtonElement).click();
    await fixture.whenStable();
    expect(root.querySelector('app-grants-editor tbody')).toBeNull();

    (root.querySelectorAll('.bar button')[1] as HTMLButtonElement).click();
    await fixture.whenStable();

    expect(root.querySelector('app-grants-editor tbody td')?.textContent).toContain('Ada');
  });

  it('shows the server message when saving is refused and keeps the changes', async () => {
    const { fixture, http, root, pick } = await render();
    await pick('f1');
    (root.querySelector('app-grants-editor tbody button') as HTMLButtonElement).click();
    await fixture.whenStable();
    saveButton(root).click();
    await fixture.whenStable();
    clickDialog(1);
    await answerRead(http);
    const put = await vi.waitFor(() => http.expectOne((r) => r.method === 'PUT'));
    put.flush(
      { detail: 'You do not have permission to do that.' },
      { status: 403, statusText: 'Forbidden' },
    );
    await fixture.whenStable();

    expect(root.querySelector('[role=alert]')?.textContent).toContain('You do not have permission');
    expect(saveButton(root).disabled).toBe(false);
  });
});

// ------------------------------------------------------------------------------------------------------------------ audit

describe('AuditPage', () => {
  it('shows each result as a coloured chip and counts the results on the page', async () => {
    const { root } = await render([
      entry('e1', 'auth.login'),
      entry('e2', 'auth.login', 'Failure'),
      entry('e3', 'folder.read', 'Denied'),
    ]);

    expect(
      Array.from(root.querySelectorAll('app-audit-table .dm-chip')).map((chip) => [
        chip.textContent?.trim(),
        chip.getAttribute('data-tone'),
      ]),
    ).toEqual([
      ['Success', 'ok'],
      ['Failure', 'bad'],
      ['Denied', 'warn'],
    ]);
    expect(
      Array.from(root.querySelectorAll('.dm-stat')).map((tile) => [
        tile.querySelector('.dm-caption')?.textContent?.trim(),
        tile.querySelector('b')?.textContent?.trim(),
      ]),
    ).toEqual([
      ['Succeeded', '1'],
      ['Denied', '1'],
      ['Failed', '1'],
    ]);
  });

  it('puts the filters, then the entries, in cards, with the number of entries under the table', async () => {
    const { root } = await render();

    expect(root.querySelectorAll('.dm-card')).toHaveLength(2);
    expect(root.querySelector('.filters app-audit-filter-form')).not.toBeNull();
    expect(root.querySelector('.results app-audit-table')).not.toBeNull();
    expect(root.querySelector('.results .dm-foot')?.textContent).toContain('1 entry');
  });

  it('keeps the person filter a real, labelled select (a native one, in a Material field)', async () => {
    const { root } = await render();

    const select = root.querySelector('select#audit-user') as HTMLSelectElement;
    expect(select).not.toBeNull();
    expect(select.closest('mat-form-field')?.querySelector('mat-label')?.textContent).toBe(
      'Person',
    );
    expect(Array.from(select.options).map((o) => o.textContent?.trim())).toEqual([
      'Everybody',
      'Ada',
    ]);
  });

  const isAudit = (r: { url: string; method: string }) =>
    r.url === '/api/admin/audit' && r.method === 'GET';
  const entry = (
    id: string,
    action: string,
    outcome: 'Success' | 'Failure' | 'Denied' = 'Success',
  ) => ({
    id,
    occurredAt: '2026-11-17T10:00:00Z',
    userId: 'u1',
    action,
    outcome,
    resourceType: null,
    resourceId: null,
    correlationId: null,
    details: null,
  });

  async function render(items = [entry('e1', 'auth.login')]) {
    const http = configure();
    const fixture = TestBed.createComponent(AuditPage);
    fixture.detectChanges();
    http.expectOne(isUsers).flush(paged([user('u1', 'Ada')]));
    http.expectOne(isAudit).flush(paged(items, items.length));
    await fixture.whenStable();
    return { fixture, http, root: fixture.nativeElement as HTMLElement };
  }

  it("shows the newest entries with the person's name", async () => {
    const { root } = await render();

    const cells = Array.from(root.querySelectorAll('app-audit-table tbody td')).map((td) =>
      td.textContent?.trim(),
    );
    expect(cells[1]).toBe('Ada');
    expect(cells[2]).toBe('auth.login');
  });

  it('applies a filter from the first page', async () => {
    const { fixture, http, root } = await render();
    const action = root.querySelector('input[formcontrolname=action]') as HTMLInputElement;
    action.value = 'chat.';
    action.dispatchEvent(new Event('input'));
    await fixture.whenStable();

    (root.querySelector('app-audit-filter-form button[type=submit]') as HTMLButtonElement).click();
    const request = http.expectOne(isAudit);
    expect(request.request.params.get('action')).toBe('chat.');
    expect(request.request.params.get('page')).toBe('1');
    request.flush(paged([]));
    await fixture.whenStable();

    expect(root.querySelector('app-empty-state h2')?.textContent).toBe('Nothing matches');
  });

  it('shows the server message when the log is refused, and not the empty state', async () => {
    const http = configure();
    const fixture = TestBed.createComponent(AuditPage);
    fixture.detectChanges();
    http.expectOne(isUsers).flush(paged([]));
    http.expectOne(isAudit).flush(null, { status: 403, statusText: 'Forbidden' });
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;

    expect(root.querySelector('[role=alert]')?.textContent).toContain('You do not have permission');
    expect(root.querySelector('app-empty-state')).toBeNull();
  });
});
