import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import type { FolderSummary } from '../../../shared/api/models';
import { FoldersStore } from './folders.store';

const folder = (id: string, name: string, canWrite = false): FolderSummary => ({
  id,
  name,
  description: `${name} documents`,
  canWrite,
});

function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      FoldersStore,
    ],
  });
  return { store: TestBed.inject(FoldersStore), http: TestBed.inject(HttpTestingController) };
}

describe('FoldersStore', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('loads the folders, sorted by name regardless of case', () => {
    const { store, http } = setup();

    store.load();
    expect(store.loading()).toBe(true);
    http
      .expectOne('/api/folders')
      .flush([folder('2', 'policies'), folder('1', 'Circulars', true), folder('3', 'Archive')]);

    expect(store.loading()).toBe(false);
    expect(store.folders().map((f) => f.name)).toEqual(['Archive', 'Circulars', 'policies']);
    expect(store.error()).toBeNull();
  });

  it('shows the server message when loading fails', () => {
    const { store, http } = setup();

    store.load();
    http
      .expectOne('/api/folders')
      .flush({ detail: 'The service is busy.' }, { status: 503, statusText: 'Unavailable' });

    expect(store.error()).toBe('The service is busy.');
    expect(store.loading()).toBe(false);
  });

  it('creates a folder with trimmed text, adds it in order and runs the callback', () => {
    const { store, http } = setup();
    store.load();
    http.expectOne('/api/folders').flush([folder('1', 'Zebra')]);
    const created = vi.fn();

    store.create('  Alpha ', ' first ', created);
    expect(store.creating()).toBe(true);
    const request = http.expectOne((r) => r.method === 'POST' && r.url === '/api/folders');
    expect(request.request.body).toEqual({ name: 'Alpha', description: 'first' });
    request.flush(folder('2', 'Alpha', true), { status: 201, statusText: 'Created' });

    expect(store.folders().map((f) => f.name)).toEqual(['Alpha', 'Zebra']);
    expect(store.creating()).toBe(false);
    expect(created).toHaveBeenCalledOnce();
  });

  it('keeps the form and shows the field message when the server refuses the name', () => {
    const { store, http } = setup();
    const created = vi.fn();

    store.create('', '', created);
    http
      .expectOne('/api/folders')
      .flush(
        { detail: 'Invalid.', errors: { name: ["'Name' must not be empty."] } },
        { status: 400, statusText: 'Bad Request' },
      );

    expect(store.createError()).toBe("'Name' must not be empty.");
    expect(store.creating()).toBe(false);
    expect(created).not.toHaveBeenCalled();
  });

  it('shows the 403 words when a non-admin somehow tries (the server decides, not the page)', () => {
    const { store, http } = setup();

    store.create('X', '', () => undefined);
    http.expectOne('/api/folders').flush(null, { status: 403, statusText: 'Forbidden' });

    expect(store.createError()).toBe('You do not have permission to do that.');
  });

  it('ignores a second create while one is in flight (a double click)', () => {
    const { store, http } = setup();

    store.create('A', '', () => undefined);
    store.create('A', '', () => undefined);

    http.expectOne('/api/folders').flush(folder('1', 'A'), { status: 201, statusText: 'Created' });
  });
});
