import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import type { AuditLogItem, FolderGrantEntry, UserProfile } from '../../../shared/api/models';
import { AUDIT_PAGE_SIZE, AuditStore, NO_FILTERS, toParams } from './audit.store';
import { PermissionsStore } from './permissions.store';
import { USERS_PAGE_SIZE, UsersStore } from './users.store';

const user = (id: string, name: string, role: UserProfile['role'] = 'Viewer'): UserProfile => ({
  id,
  email: `${name.toLowerCase()}@example.test`,
  displayName: name,
  role,
  department: 'IT',
  language: 'en',
});
const paged = <T>(items: T[], page = 1, totalCount = items.length) => ({
  items,
  page,
  pageSize: 50,
  totalCount,
});

let controller: HttpTestingController | null = null;
function setup<T>(store: new () => T) {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      store as never,
    ],
  });
  controller = TestBed.inject(HttpTestingController);
  return { store: TestBed.inject(store as never) as T, http: controller };
}
const isUsers = (r: { url: string; method: string }) =>
  r.url === '/api/admin/users' && r.method === 'GET';

afterEach(() => {
  try {
    controller?.verify();
  } finally {
    controller = null;
    TestBed.resetTestingModule();
  }
});

describe('UsersStore', () => {
  it('loads a page of users', () => {
    const { store, http } = setup(UsersStore);

    store.load();
    const request = http.expectOne(isUsers);
    expect(request.request.params.get('pageSize')).toBe(String(USERS_PAGE_SIZE));
    request.flush(paged([user('1', 'Ada', 'Admin'), user('2', 'Bob')], 1, 120));

    expect(store.users().map((u) => u.displayName)).toEqual(['Ada', 'Bob']);
    expect(store.pageCount()).toBe(3);
    expect(store.loading()).toBe(false);
  });

  it('shows the server message when the list is refused (a non-admin gets 403)', () => {
    const { store, http } = setup(UsersStore);

    store.load();
    http.expectOne(isUsers).flush(null, { status: 403, statusText: 'Forbidden' });

    expect(store.error()).toBe('You do not have permission to do that.');
  });

  it('creates a user, then reloads the list and tells the form to reset', () => {
    const { store, http } = setup(UsersStore);
    const created = vi.fn();

    store.create(
      {
        email: 'new@example.test',
        displayName: 'New',
        password: 'a-long-passphrase',
        role: 'Viewer',
        department: 'HR',
        language: 'en',
      },
      created,
    );
    expect(store.creating()).toBe(true);
    const post = http.expectOne((r) => r.method === 'POST' && r.url === '/api/admin/users');
    expect(post.request.body).toMatchObject({ email: 'new@example.test', role: 'Viewer' });
    post.flush(user('3', 'New'), { status: 201, statusText: 'Created' });
    http.expectOne(isUsers).flush(paged([user('3', 'New')]));

    expect(created).toHaveBeenCalledOnce();
    expect(store.creating()).toBe(false);
    expect(store.users().map((u) => u.displayName)).toEqual(['New']);
  });

  it('keeps the form and shows the first field message when the server refuses the new user', () => {
    const { store, http } = setup(UsersStore);
    const created = vi.fn();

    store.create(
      {
        email: 'x',
        displayName: 'X',
        password: 'short',
        role: 'Viewer',
        department: '',
        language: 'en',
      },
      created,
    );
    http
      .expectOne((r) => r.method === 'POST')
      .flush(
        {
          detail: 'Invalid.',
          errors: { password: ["'Password' must be at least 12 characters."] },
        },
        { status: 400, statusText: 'Bad Request' },
      );

    expect(store.createError()).toBe("'Password' must be at least 12 characters.");
    expect(created).not.toHaveBeenCalled();
    expect(store.creating()).toBe(false);
  });

  it('changes a role only after the server agrees, and ignores a second click meanwhile', () => {
    const { store, http } = setup(UsersStore);
    store.load();
    http.expectOne(isUsers).flush(paged([user('2', 'Bob')]));

    store.changeRole(store.users()[0], 'Manager');
    store.changeRole(store.users()[0], 'Admin'); // while the first is in flight
    expect(store.users()[0].role).toBe('Viewer'); // nothing changes on screen yet
    const request = http.expectOne(
      (r) => r.method === 'PUT' && r.url === '/api/admin/users/2/role',
    );
    expect(request.request.body).toEqual({ role: 'Manager' });
    request.flush(null, { status: 204, statusText: 'No Content' });

    expect(store.users()[0].role).toBe('Manager');
    expect(store.busyIds().size).toBe(0);
  });

  it('leaves the role alone and says why when the server refuses the change', () => {
    const { store, http } = setup(UsersStore);
    store.load();
    http.expectOne(isUsers).flush(paged([user('2', 'Bob', 'Admin')]));

    store.changeRole(store.users()[0], 'Viewer');
    http
      .expectOne((r) => r.method === 'PUT')
      .flush(
        { detail: 'There must be at least one Admin.' },
        { status: 409, statusText: 'Conflict' },
      );

    expect(store.users()[0].role).toBe('Admin');
    expect(store.actionError()).toBe('There must be at least one Admin.');
  });

  it('does not call the server for a role the user already has', () => {
    const { store, http } = setup(UsersStore);
    store.load();
    http.expectOne(isUsers).flush(paged([user('2', 'Bob')]));

    store.changeRole(store.users()[0], 'Viewer');

    http.expectNone((r) => r.method === 'PUT');
  });
});

const grant = (
  userId: string,
  name: string,
  access: FolderGrantEntry['access'],
): FolderGrantEntry => ({
  userId,
  email: `${name.toLowerCase()}@example.test`,
  displayName: name,
  role: 'Viewer',
  access,
});

describe('PermissionsStore', () => {
  function loaded() {
    const world = setup(PermissionsStore);
    world.store.load();
    world.http.expectOne('/api/folders').flush([
      { id: 'f2', name: 'policies', description: '', canWrite: true },
      { id: 'f1', name: 'Circulars', description: '', canWrite: true },
    ]);
    world.http
      .expectOne(isUsers)
      .flush(paged([user('u1', 'Ada'), user('u2', 'Bob'), user('u3', 'Cy')]));
    return world;
  }
  const GRANTS = [grant('u1', 'Ada', 'Write'), grant('u2', 'Bob', 'Read')];
  const isGet = (r: { url: string; method: string }) =>
    r.url === '/api/folders/f1/permissions' && r.method === 'GET';

  function selected() {
    const world = loaded();
    world.store.selectFolder('f1');
    world.http.expectOne('/api/folders/f1/permissions').flush(GRANTS);
    return world;
  }

  /** Saving first reads the grants again (so a stale draft cannot undo somebody else's change); this answers that read as "unchanged". */
  function save(world: ReturnType<typeof selected>, latest: FolderGrantEntry[] = GRANTS) {
    world.store.save();
    world.http.expectOne(isGet).flush(latest);
  }

  it('loads the folders (sorted) and the users to choose from', () => {
    const { store } = loaded();

    expect(store.folders().map((f) => f.name)).toEqual(['Circulars', 'policies']);
    expect(store.users()).toHaveLength(3);
  });

  it('loads the grants of the chosen folder, and they are not a change yet', () => {
    const { store } = selected();

    expect(store.draft().map((g) => [g.displayName, g.access])).toEqual([
      ['Ada', 'Write'],
      ['Bob', 'Read'],
    ]);
    expect(store.dirty()).toBe(false);
  });

  it('offers only users that have no grant yet', () => {
    const { store } = selected();

    expect(store.addable().map((u) => u.displayName)).toEqual(['Cy']);
  });

  it('keeps a draft: add, change and remove are changes that can be discarded', () => {
    const { store } = selected();

    store.add('u3', 'Read');
    store.setAccess('u2', 'Write');
    store.remove('u1');
    expect(store.draft().map((g) => [g.displayName, g.access])).toEqual([
      ['Bob', 'Write'],
      ['Cy', 'Read'],
    ]);
    expect(store.dirty()).toBe(true);

    store.discard();
    expect(store.draft().map((g) => g.displayName)).toEqual(['Ada', 'Bob']);
    expect(store.dirty()).toBe(false);
  });

  it('is not a change when an edit is undone by hand', () => {
    const { store } = selected();

    store.setAccess('u2', 'Write');
    store.setAccess('u2', 'Read');

    expect(store.dirty()).toBe(false);
  });

  it('does not add somebody twice or somebody unknown', () => {
    const { store } = selected();

    store.add('u1', 'Read');
    store.add('nobody', 'Read');

    expect(store.draft()).toHaveLength(2);
  });

  it('saves the WHOLE set in one PUT and then has nothing left to save', () => {
    const { store, http } = selected();
    store.add('u3', 'Write');

    save({ store, http });
    expect(store.saving()).toBe(true);
    const request = http.expectOne(
      (r) => r.method === 'PUT' && r.url === '/api/folders/f1/permissions',
    );
    expect(request.request.body).toEqual({
      grants: [
        { userId: 'u1', access: 'Write' },
        { userId: 'u2', access: 'Read' },
        { userId: 'u3', access: 'Write' },
      ],
    });
    request.flush(null, { status: 204, statusText: 'No Content' });

    expect(store.saving()).toBe(false);
    expect(store.justSaved()).toBe(true);
    expect(store.dirty()).toBe(false);
  });

  it('can save an emptied folder (an explicit "nobody"), and sends an empty list rather than nothing', () => {
    const { store, http } = selected();
    store.remove('u1');
    store.remove('u2');

    save({ store, http });

    const request = http.expectOne((r) => r.method === 'PUT');
    expect(request.request.body).toEqual({ grants: [] });
    request.flush(null, { status: 204, statusText: 'No Content' });
  });

  it('sends nothing when there is nothing to save, and nothing twice', () => {
    const { store, http } = selected();

    store.save();
    http.expectNone((r) => r.method === 'PUT');

    store.setAccess('u2', 'Write');
    store.save();
    store.save(); // while the first is still reading the grants again
    http.expectOne(isGet).flush(GRANTS);
    http
      .expectOne((r) => r.method === 'PUT')
      .flush(null, { status: 204, statusText: 'No Content' });
  });

  it("does not overwrite somebody else's change: when the grants are not what the page opened with, nothing is saved and the current ones are shown", () => {
    const { store, http } = selected();
    store.add('u3', 'Read'); // this Admin adds Cy ...

    store.save();
    // ... but meanwhile another Admin removed Bob. A PUT of this draft would bring Bob back.
    http.expectOne(isGet).flush([grant('u1', 'Ada', 'Write')]);
    http.expectNone((r) => r.method === 'PUT');
    http.expectOne(isGet).flush([grant('u1', 'Ada', 'Write')]); // the page re-reads and shows what the folder has now

    expect(store.saveError()).toContain('Somebody else changed');
    expect(store.draft().map((g) => g.displayName)).toEqual(['Ada']);
    expect(store.dirty()).toBe(false);
    expect(store.saving()).toBe(false);
  });

  it('does not let a save that finishes after another folder was chosen touch that folder', () => {
    const { store, http } = selected();
    store.setAccess('u2', 'Write');
    save({ store, http });
    const put = http.expectOne((r) => r.method === 'PUT');

    store.selectFolder('f2');
    http.expectOne('/api/folders/f2/permissions').flush([grant('u3', 'Cy', 'Read')]);
    put.flush(null, { status: 204, statusText: 'No Content' });

    expect(store.draft().map((g) => g.displayName)).toEqual(['Cy']);
    expect(store.dirty()).toBe(false);
    expect(store.justSaved()).toBe(false);
    expect(store.saving()).toBe(false);
  });

  it('shows the server message when the grants cannot be read before saving', () => {
    const { store, http } = selected();
    store.setAccess('u2', 'Write');

    store.save();
    http.expectOne(isGet).flush(null, { status: 403, statusText: 'Forbidden' });

    expect(store.saveError()).toBe('You do not have permission to do that.');
    expect(store.saving()).toBe(false);
    http.expectNone((r) => r.method === 'PUT');
  });

  it('keeps the draft and shows the server message when saving fails', () => {
    const { store, http } = selected();
    store.setAccess('u2', 'Write');

    save({ store, http });
    http
      .expectOne((r) => r.method === 'PUT')
      .flush(
        { detail: 'Each user can appear only once.' },
        { status: 400, statusText: 'Bad Request' },
      );

    expect(store.saveError()).toBe('Each user can appear only once.');
    expect(store.dirty()).toBe(true);
    expect(store.saving()).toBe(false);
  });

  it('forgets the draft when another folder is chosen, and ignores a late answer for the old one', () => {
    const { store, http } = loaded();
    store.selectFolder('f1');
    const late = http.expectOne('/api/folders/f1/permissions');

    store.selectFolder('f2');
    late.flush([grant('u1', 'Ada', 'Write')]);
    http.expectOne('/api/folders/f2/permissions').flush([grant('u3', 'Cy', 'Read')]);

    expect(store.draft().map((g) => g.displayName)).toEqual(['Cy']);
  });
});

const entry = (id: string, action: string, userId: string | null = null): AuditLogItem => ({
  id,
  occurredAt: '2026-11-17T10:00:00Z',
  userId,
  action,
  outcome: 'Success',
  resourceType: null,
  resourceId: null,
  correlationId: null,
  details: null,
});
const isAudit = (r: { url: string; method: string }) =>
  r.url === '/api/admin/audit' && r.method === 'GET';

describe('AuditStore', () => {
  it('loads the users (to name the rows) and the newest entries', () => {
    const { store, http } = setup(AuditStore);

    store.start();
    http.expectOne(isUsers).flush(paged([user('u1', 'Ada')]));
    const request = http.expectOne(isAudit);
    expect(request.request.params.get('pageSize')).toBe(String(AUDIT_PAGE_SIZE));
    expect(request.request.params.has('userId')).toBe(false);
    request.flush(paged([entry('1', 'auth.login', 'u1')], 1, 120));

    expect(store.items()).toHaveLength(1);
    expect(store.pageCount()).toBe(3);
    expect(store.users().map((u) => u.displayName)).toEqual(['Ada']);
  });

  it('still loads the log when the user list cannot be read', () => {
    const { store, http } = setup(AuditStore);

    store.start();
    http.expectOne(isUsers).flush(null, { status: 500, statusText: 'Error' });
    http.expectOne(isAudit).flush(paged([entry('1', 'auth.login')]));

    expect(store.items()).toHaveLength(1);
    expect(store.error()).toBeNull();
  });

  it('applies filters from the first page', () => {
    const { store, http } = setup(AuditStore);
    store.start();
    http.expectOne(isUsers).flush(paged([]));
    http.expectOne(isAudit).flush(paged([entry('1', 'x')], 1, 200));
    store.goTo(3);
    http.expectOne(isAudit).flush(paged([], 3, 200));

    store.apply({ userId: 'u1', action: ' auth. ', fromDay: '', toDay: '' });

    const request = http.expectOne(isAudit);
    expect(request.request.params.get('userId')).toBe('u1');
    expect(request.request.params.get('action')).toBe('auth.');
    expect(request.request.params.get('page')).toBe('1');
    request.flush(paged([]));
  });

  it('pages, but never outside the range', () => {
    const { store, http } = setup(AuditStore);
    store.start();
    http.expectOne(isUsers).flush(paged([]));
    http.expectOne(isAudit).flush(paged([entry('1', 'x')], 1, 120));

    store.goTo(99);
    expect(http.expectOne(isAudit).request.params.get('page')).toBe('3');
  });

  it('shows the server message when the log is refused', () => {
    const { store, http } = setup(AuditStore);

    store.start();
    http.expectOne(isUsers).flush(paged([]));
    http.expectOne(isAudit).flush(null, { status: 403, statusText: 'Forbidden' });

    expect(store.error()).toBe('You do not have permission to do that.');
  });
});

describe('toParams', () => {
  it('leaves out empty filters', () => {
    expect(toParams(NO_FILTERS, 2)).toEqual({ page: 2, pageSize: AUDIT_PAGE_SIZE });
  });

  it('turns calendar days into the instants that bound them, the whole last day included', () => {
    const params = toParams({ ...NO_FILTERS, fromDay: '2026-11-17', toDay: '2026-11-17' }, 1);

    expect(new Date(params.from as string).getTime()).toBe(
      new Date(2026, 10, 17, 0, 0, 0, 0).getTime(),
    );
    expect(new Date(params.to as string).getTime()).toBe(
      new Date(2026, 10, 17, 23, 59, 59, 999).getTime(),
    );
  });

  it.each(['', 'yesterday', '2026-13-45x', '17/11/2026'])(
    'ignores a day that is not a date: %j',
    (day) => {
      const params = toParams({ ...NO_FILTERS, fromDay: day, toDay: day }, 1);

      expect(params.from).toBeUndefined();
      expect(params.to).toBeUndefined();
    },
  );
});

describe('answers that arrive out of order', () => {
  it('shows only the newest users page: an older request is cancelled', () => {
    const { store, http } = setup(UsersStore);

    store.load(1);
    store.load(2);
    const [older, newer] = http.match(isUsers);

    expect(older.cancelled).toBe(true);
    newer.flush(paged([user('9', 'Page Two')], 2, 120));
    expect(store.users().map((u) => u.displayName)).toEqual(['Page Two']);
    expect(store.page()).toBe(2);
  });

  it('shows only the rows of the newest audit filter', () => {
    const { store, http } = setup(AuditStore);
    store.apply({ userId: '', action: 'auth.', fromDay: '', toDay: '' });
    store.apply({ userId: '', action: 'chat.', fromDay: '', toDay: '' });
    const [older, newer] = http.match(isAudit);

    expect(older.cancelled).toBe(true);
    expect(newer.request.params.get('action')).toBe('chat.');
    newer.flush(paged([entry('2', 'chat.message')]));
    expect(store.items().map((i) => i.action)).toEqual(['chat.message']);
    expect(store.loading()).toBe(false);
  });
});

describe('a save that belongs to a screen that is gone (review round 2)', () => {
  it('does not send a draft after the same folder was chosen again (which starts a new draft)', () => {
    const { store, http } = setup(PermissionsStore);
    store.load();
    http
      .expectOne('/api/folders')
      .flush([{ id: 'f1', name: 'Circulars', description: '', canWrite: true }]);
    http.expectOne(isUsers).flush(paged([user('u1', 'Ada'), user('u2', 'Bob')]));
    store.selectFolder('f1');
    http.expectOne('/api/folders/f1/permissions').flush([grant('u1', 'Ada', 'Write')]);
    store.add('u2', 'Read');

    store.save();
    const read = http.expectOne(
      (r) => r.method === 'GET' && r.url === '/api/folders/f1/permissions',
    );
    store.selectFolder('f2'); // away ...
    store.selectFolder('f1'); // ... and back: a fresh copy of the server's state, not the draft that was being saved
    read.flush([grant('u1', 'Ada', 'Write')]);
    http
      .match((r) => r.method === 'GET' && r.url.startsWith('/api/folders/'))
      .forEach((r) => r.flush([grant('u1', 'Ada', 'Write')]));

    http.expectNone((r) => r.method === 'PUT');
    expect(store.saving()).toBe(false);
    expect(store.draft().map((g) => g.displayName)).toEqual(['Ada']);
    expect(store.saveError()).toBeNull(); // no message about a list the person is no longer looking at
  });

  it('says so, and keeps the edits, when the list was edited while the permissions were being read again', () => {
    const { store, http } = setup(PermissionsStore);
    store.load();
    http
      .expectOne('/api/folders')
      .flush([{ id: 'f1', name: 'Circulars', description: '', canWrite: true }]);
    http.expectOne(isUsers).flush(paged([user('u1', 'Ada'), user('u2', 'Bob')]));
    store.selectFolder('f1');
    http.expectOne('/api/folders/f1/permissions').flush([grant('u1', 'Ada', 'Write')]);
    store.add('u2', 'Read');

    store.save();
    const read = http.expectOne(
      (r) => r.method === 'GET' && r.url === '/api/folders/f1/permissions',
    );
    store.setAccess('u2', 'Write'); // one more change, before the answer
    read.flush([grant('u1', 'Ada', 'Write')]);

    http.expectNone((r) => r.method === 'PUT'); // neither the old draft nor the new one was sent
    expect(store.saving()).toBe(false);
    expect(store.saveError()).toContain('nothing was saved');
    expect(store.draft().find((g) => g.userId === 'u2')?.access).toBe('Write'); // the edit is still there
  });
});
