import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { EnvironmentInjector, createEnvironmentInjector } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import type { DocumentStatus, DocumentSummary } from '../../../shared/api/models';
import { DocumentsStore, MAX_QUEUED_UPLOADS, POLL_FAST_MS } from './documents.store';

const A = '8f14e45f-ceea-467a-9575-1e6a1c0a5d01';
const B = '9a24e45f-ceea-467a-9575-1e6a1c0a5d02';

const doc = (id: string, status: DocumentStatus = 'Ready', folderId = A): DocumentSummary => ({
  id,
  folderId,
  fileName: `${id}.pdf`,
  sizeBytes: 1000,
  status,
  chunkCount: 1,
  createdAt: '2026-11-17T10:00:00Z',
  updatedAt: '2026-11-17T10:00:00Z',
});
const folder = (id: string) => ({
  id,
  name: 'Folder',
  description: '',
  canWrite: true,
  createdAt: '2026-11-01T00:00:00Z',
});
const page = (items: DocumentSummary[], totalCount = items.length) => ({
  items,
  page: 1,
  pageSize: 50,
  totalCount,
});
const isList = (id: string) => (r: { url: string; method: string }) =>
  r.url === `/api/folders/${id}/documents` && r.method === 'GET';
const pdf = (name = 'a.pdf') => new File(['%PDF-1.7 hello'], name, { type: 'application/pdf' });

let controller: HttpTestingController | null = null;

function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      DocumentsStore,
    ],
  });
  controller = TestBed.inject(HttpTestingController);
  return { store: TestBed.inject(DocumentsStore), http: controller };
}

function open(
  store: DocumentsStore,
  http: HttpTestingController,
  id: string,
  docs: DocumentSummary[],
  total = docs.length,
) {
  store.open(id);
  http.expectOne(`/api/folders/${id}`).flush(folder(id));
  http.expectOne(isList(id)).flush(page(docs, total));
}

// Found in review: an id from the address bar, uploads that outlive their folder, an unbounded queue, and a poll that undid a delete or cut a long list.
describe('DocumentsStore: hardening', () => {
  afterEach(() => {
    vi.useRealTimers();
    try {
      controller?.verify();
    } finally {
      controller = null;
      TestBed.resetTestingModule();
    }
  });

  it.each(['../../admin/users', '..%2F..%2Fadmin', 'abc', ''])(
    'asks the server nothing for the folder id "%s"',
    (id) => {
      const { store, http } = setup();

      store.open(id);

      http.expectNone(() => true);
      expect(store.error()).toBe('That folder was not found.');
      expect(store.loading()).toBe(false);
    },
  );

  describe('uploads and the folder they were chosen for', () => {
    it('cancels the running upload and drops the queue when another folder is opened, and never lists the file there', async () => {
      const { store, http } = setup();
      open(store, http, A, []);
      store.upload([pdf('one.pdf'), pdf('two.pdf')]);
      const running = await vi.waitFor(() =>
        http.expectOne((r) => r.method === 'POST' && r.url === `/api/folders/${A}/documents`),
      );

      store.open(B);
      expect(running.cancelled).toBe(true);
      http.expectOne(`/api/folders/${B}`).flush(folder(B));
      http.expectOne(isList(B)).flush(page([]));
      await new Promise((resolve) => setTimeout(resolve, 20));

      expect(store.uploads()).toEqual([]);
      expect(store.documents()).toEqual([]);
      http.expectNone((r) => r.method === 'POST'); // the second file was not sent to either folder
    });

    it('refuses files beyond the queue limit instead of queueing them', async () => {
      const { store, http } = setup();
      open(store, http, A, []);

      store.upload(Array.from({ length: MAX_QUEUED_UPLOADS + 10 }, (_, i) => pdf(`f${i}.pdf`)));

      expect(store.uploads()).toHaveLength(MAX_QUEUED_UPLOADS);
      expect(store.actionError()).toContain('Too many files at once');

      // leave the folder: the running upload is cancelled and the rest of the queue dropped
      const running = await vi.waitFor(() => http.expectOne((r) => r.method === 'POST'));
      store.open(B);
      expect(running.cancelled).toBe(true);
      http.expectOne(`/api/folders/${B}`).flush(folder(B));
      http.expectOne(isList(B)).flush(page([]));
    });
  });

  describe('polling', () => {
    beforeEach(() => vi.useFakeTimers());

    it('does not bring back a document that was deleted while a poll was already on its way', () => {
      const { store, http } = setup();
      open(store, http, A, [doc('a', 'Pending'), doc('b')]);
      vi.advanceTimersByTime(POLL_FAST_MS);
      const poll = http.expectOne(isList(A)); // asked before the delete ...

      store.remove(store.documents()[0]);
      http
        .expectOne((r) => r.method === 'DELETE')
        .flush(null, { status: 204, statusText: 'No Content' });
      poll.flush(page([doc('a', 'Pending'), doc('b')])); // ... and answered after it, still listing "a"

      expect(store.documents().map((d) => d.id)).toEqual(['b']);
    });

    it('does not cut a long list back to what one poll can ask for (after "Show more" past 200)', () => {
      const { store, http } = setup();
      const all = Array.from({ length: 250 }, (_, i) =>
        doc(`d${i}`, i === 0 ? 'Pending' : 'Ready'),
      );
      open(store, http, A, all.slice(0, 50), 250);
      for (let p = 2; p <= 5; p++) {
        store.loadMore();
        http.expectOne(isList(A)).flush({
          items: all.slice((p - 1) * 50, p * 50),
          page: p,
          pageSize: 50,
          totalCount: 250,
        });
      }
      expect(store.documents()).toHaveLength(250);

      vi.advanceTimersByTime(POLL_FAST_MS);
      const poll = http.expectOne(isList(A));
      expect(poll.request.params.get('pageSize')).toBe('200');
      poll.flush({
        items: [{ ...all[0], status: 'Ready' }, ...all.slice(1, 200)],
        page: 1,
        pageSize: 200,
        totalCount: 250,
      });

      expect(store.documents()).toHaveLength(250);
      expect(store.documents()[0].status).toBe('Ready');
      expect(store.hasMore()).toBe(false);
    });

    it('shows a document that appeared meanwhile (another person uploaded) at the top', () => {
      const { store, http } = setup();
      open(store, http, A, [doc('a', 'Pending'), doc('b')]);

      vi.advanceTimersByTime(POLL_FAST_MS);
      http.expectOne(isList(A)).flush(page([doc('new', 'Pending'), doc('a', 'Ready'), doc('b')]));

      expect(store.documents().map((d) => d.id)).toEqual(['new', 'a', 'b']);
    });
  });
});

describe('DocumentsStore: late answers (review round 2)', () => {
  afterEach(() => {
    vi.useRealTimers();
    try {
      controller?.verify();
    } finally {
      controller = null;
      TestBed.resetTestingModule();
    }
  });

  it('does not hide a document that was uploaded while a poll was already on its way', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    const { store, http } = setup();
    open(store, http, A, [doc('a', 'Pending')]);
    vi.advanceTimersByTime(POLL_FAST_MS);
    const poll = http.expectOne(isList(A)); // asked before the upload finished ...

    store.upload([pdf('new.pdf')]);
    const upload = await vi.waitFor(() => http.expectOne((r) => r.method === 'POST'));
    upload.flush(doc('new', 'Pending'), { status: 201, statusText: 'Created' });
    expect(store.documents().map((d) => d.id)).toEqual(['new', 'a']);
    poll.flush(page([doc('a', 'Ready')])); // ... and answered after it, without the new one

    expect(store.documents().map((d) => d.id)).toEqual(['new', 'a']);
    expect(store.documents()[1].status).toBe('Ready');
  });

  it('does not bring back a document that was deleted while a "Show more" page was on its way', () => {
    const { store, http } = setup();
    open(store, http, A, [doc('a'), doc('b')], 4);
    store.loadMore();
    const more = http.expectOne(isList(A));

    store.remove(store.documents()[0]);
    http
      .expectOne((r) => r.method === 'DELETE')
      .flush(null, { status: 204, statusText: 'No Content' });
    more.flush({ items: [doc('a'), doc('c')], page: 2, pageSize: 50, totalCount: 4 });

    expect(store.documents().map((d) => d.id)).toEqual(['b', 'c']);
  });

  it('keeps every document uploaded while a poll was on its way, not only the last one', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    const { store, http } = setup();
    open(store, http, A, [doc('a', 'Pending')]);
    vi.advanceTimersByTime(POLL_FAST_MS);
    const poll = http.expectOne(isList(A)); // asked before either upload finished

    store.upload([pdf('one.pdf'), pdf('two.pdf')]);
    const first = await vi.waitFor(() => http.expectOne((r) => r.method === 'POST'));
    first.flush(doc('one', 'Pending'), { status: 201, statusText: 'Created' });
    const second = await vi.waitFor(() => http.expectOne((r) => r.method === 'POST'));
    second.flush(doc('two', 'Pending'), { status: 201, statusText: 'Created' });
    poll.flush(page([doc('a', 'Ready')])); // lists neither of them yet

    expect(store.documents().map((d) => d.id)).toEqual(['one', 'two', 'a']);
  });

  it('does not keep a document somebody else deleted: a poll asked after the upload finished is the authority', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    const { store, http } = setup();
    open(store, http, A, []);
    store.upload([pdf('new.pdf')]);
    const upload = await vi.waitFor(() => http.expectOne((r) => r.method === 'POST'));
    upload.flush(doc('new', 'Pending'), { status: 201, statusText: 'Created' });
    expect(store.documents().map((d) => d.id)).toEqual(['new']);

    vi.advanceTimersByTime(POLL_FAST_MS);
    http.expectOne(isList(A)).flush(page([])); // asked after the upload, and it is not there any more

    expect(store.documents()).toEqual([]);
    vi.advanceTimersByTime(120_000);
    http.expectNone(isList(A)); // no ghost "Processing" row, so nothing is waited for and the page stops polling
  });

  it('sends nothing for a file that was still being checked when the page went away', async () => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([errorInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    controller = TestBed.inject(HttpTestingController);
    // The store gets an injector of its own, so only the PAGE goes away: the HTTP client stays alive and WOULD send the request.
    const pageInjector = createEnvironmentInjector(
      [DocumentsStore],
      TestBed.inject(EnvironmentInjector),
    );
    const store = pageInjector.get(DocumentsStore);
    open(store, controller, A, []);

    store.upload([pdf()]);
    pageInjector.destroy(); // the page is gone while the file is read
    await new Promise((resolve) => setTimeout(resolve, 30));

    controller.expectNone((r) => r.method === 'POST');
  });
});
