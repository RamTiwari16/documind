import { HttpEventType, provideHttpClient, withInterceptors } from '@angular/common/http';
import {
  HttpTestingController,
  TestRequest,
  provideHttpClientTesting,
} from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import type { DocumentSummary, DocumentStatus } from '../../../shared/api/models';
import { DocumentsStore, FAST_PHASE_MS, POLL_FAST_MS, POLL_SLOW_MS } from './documents.store';

const doc = (
  id: string,
  status: DocumentStatus = 'Ready',
  extra: Partial<DocumentSummary> = {},
): DocumentSummary => ({
  id,
  folderId: '8f14e45f-ceea-467a-9575-1e6a1c0a5d01',
  fileName: `${id}.pdf`,
  sizeBytes: 1000,
  status,
  chunkCount: status === 'Ready' ? 3 : 0,
  createdAt: '2026-11-17T10:00:00Z',
  updatedAt: '2026-11-17T10:00:00Z',
  ...extra,
});
const page = (items: DocumentSummary[], totalCount = items.length) => ({
  items,
  page: 1,
  pageSize: 50,
  totalCount,
});
const folder = (canWrite: boolean) => ({
  id: '8f14e45f-ceea-467a-9575-1e6a1c0a5d01',
  name: 'Circulars',
  description: '',
  canWrite,
  createdAt: '2026-11-01T00:00:00Z',
});
const isList = (r: { url: string; method: string }) =>
  r.url === '/api/folders/8f14e45f-ceea-467a-9575-1e6a1c0a5d01/documents' && r.method === 'GET';

// Kept outside the test so afterEach can still verify it after a test has reset the testing module (to simulate the page going away).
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
  docs: DocumentSummary[],
  canWrite = true,
): void {
  store.open('8f14e45f-ceea-467a-9575-1e6a1c0a5d01');
  http.expectOne('/api/folders/8f14e45f-ceea-467a-9575-1e6a1c0a5d01').flush(folder(canWrite));
  http.expectOne(isList).flush(page(docs));
}

const pdf = (name = 'a.pdf') => new File(['%PDF-1.7 hello'], name, { type: 'application/pdf' });

describe('DocumentsStore', () => {
  afterEach(() => {
    vi.useRealTimers();
    controller?.verify();
    controller = null;
  });

  describe('opening a folder', () => {
    it('loads the folder and its first page of documents', () => {
      const { store, http } = setup();

      store.open('8f14e45f-ceea-467a-9575-1e6a1c0a5d01');
      expect(store.loading()).toBe(true);
      http.expectOne('/api/folders/8f14e45f-ceea-467a-9575-1e6a1c0a5d01').flush(folder(true));
      const list = http.expectOne(isList);
      expect(list.request.params.get('page')).toBe('1');
      expect(list.request.params.get('pageSize')).toBe('50');
      list.flush(page([doc('a'), doc('b')], 2));

      expect(store.loading()).toBe(false);
      expect(store.folder()?.name).toBe('Circulars');
      expect(store.documents().map((d) => d.id)).toEqual(['a', 'b']);
      expect(store.canWrite()).toBe(true);
      expect(store.hasMore()).toBe(false);
    });

    it('does not offer uploads to someone without Write access', () => {
      const { store, http } = setup();

      open(store, http, [doc('a')], false);

      expect(store.canWrite()).toBe(false);
    });

    it('shows the server message when the folder cannot be opened (404 for a folder the user cannot read)', () => {
      const { store, http } = setup();

      store.open('8f14e45f-ceea-467a-9575-1e6a1c0a5d01');
      http
        .expectOne('/api/folders/8f14e45f-ceea-467a-9575-1e6a1c0a5d01')
        .flush({ detail: 'Folder not found.' }, { status: 404, statusText: 'Not Found' });
      http.match(isList); // the sibling request is cancelled when one of the two fails

      expect(store.error()).toBe('Folder not found.');
      expect(store.loading()).toBe(false);
      expect(store.documents()).toEqual([]);
    });

    it('loads the next page and does not show a document twice', () => {
      const { store, http } = setup();
      store.open('8f14e45f-ceea-467a-9575-1e6a1c0a5d01');
      http.expectOne('/api/folders/8f14e45f-ceea-467a-9575-1e6a1c0a5d01').flush(folder(true));
      http.expectOne(isList).flush(page([doc('a')], 51));
      expect(store.hasMore()).toBe(true);

      store.loadMore();
      const next = http.expectOne(isList);
      next.flush({ items: [doc('a'), doc('z')], page: 2, pageSize: 50, totalCount: 51 });

      expect(store.documents().map((d) => d.id)).toEqual(['a', 'z']);
    });
  });

  describe('live status', () => {
    beforeEach(() => vi.useFakeTimers());

    it('polls every two seconds while a document is waiting and stops when everything is settled', () => {
      const { store, http } = setup();
      open(store, http, [doc('a', 'Pending')]);
      http.expectNone(isList);

      vi.advanceTimersByTime(POLL_FAST_MS - 1);
      http.expectNone(isList);
      vi.advanceTimersByTime(1);
      http.expectOne(isList).flush(page([doc('a', 'Processing')]));
      expect(store.documents()[0].status).toBe('Processing');

      vi.advanceTimersByTime(POLL_FAST_MS);
      http.expectOne(isList).flush(page([doc('a', 'Ready')]));
      expect(store.documents()[0].status).toBe('Ready');
      expect(store.hasInFlight()).toBe(false);

      vi.advanceTimersByTime(60_000);
      http.expectNone(isList);
    });

    it('does not poll at all when every document is already settled', () => {
      const { store, http } = setup();
      open(store, http, [doc('a', 'Ready'), doc('b', 'Failed')]);

      vi.advanceTimersByTime(60_000);

      http.expectNone(isList);
    });

    it('slows down to every five seconds after the first half minute', () => {
      const { store, http } = setup();
      open(store, http, [doc('a', 'Processing')]);

      for (let elapsed = 0; elapsed < FAST_PHASE_MS; elapsed += POLL_FAST_MS) {
        vi.advanceTimersByTime(POLL_FAST_MS);
        http.expectOne(isList).flush(page([doc('a', 'Processing')]));
      }

      vi.advanceTimersByTime(POLL_SLOW_MS - 1);
      http.expectNone(isList);
      vi.advanceTimersByTime(1);
      http.expectOne(isList).flush(page([doc('a', 'Ready')]));
    });

    it('makes no request while the tab is hidden, and refreshes at once when it comes back', () => {
      const { store, http } = setup();
      const hidden = vi.spyOn(document, 'hidden', 'get').mockReturnValue(true);
      open(store, http, [doc('a', 'Processing')]);

      vi.advanceTimersByTime(POLL_FAST_MS * 5);
      http.expectNone(isList);

      hidden.mockReturnValue(false);
      document.dispatchEvent(new Event('visibilitychange'));
      http.expectOne(isList).flush(page([doc('a', 'Ready')]));

      expect(store.documents()[0].status).toBe('Ready');
      hidden.mockRestore();
    });

    it('stops with the page: no timer is left behind', () => {
      const { store, http } = setup();
      open(store, http, [doc('a', 'Pending')]);

      TestBed.resetTestingModule();
      vi.advanceTimersByTime(60_000);

      expect(store.documents()[0].status).toBe('Pending');
      http.expectNone(isList);
    });

    it('stops asking and says so when access was taken away (403) or the folder is gone (404)', () => {
      const { store, http } = setup();
      open(store, http, [doc('a', 'Pending')]);

      vi.advanceTimersByTime(POLL_FAST_MS);
      http
        .expectOne(isList)
        .flush(
          { detail: 'You cannot read this folder.' },
          { status: 403, statusText: 'Forbidden' },
        );

      expect(store.error()).toBe('You cannot read this folder.');
      vi.advanceTimersByTime(60_000);
      http.expectNone(isList);
    });

    it('keeps trying after a passing failure (a 502 while the API restarts)', () => {
      const { store, http } = setup();
      open(store, http, [doc('a', 'Pending')]);

      vi.advanceTimersByTime(POLL_FAST_MS);
      http.expectOne(isList).flush(null, { status: 502, statusText: 'Bad Gateway' });
      vi.advanceTimersByTime(POLL_FAST_MS);
      http.expectOne(isList).flush(page([doc('a', 'Ready')]));

      expect(store.documents()[0].status).toBe('Ready');
      expect(store.error()).toBeNull();
    });

    it('asks for as many documents as it already shows, so a long list does not lose its tail', () => {
      const { store, http } = setup();
      const many = Array.from({ length: 80 }, (_, i) =>
        doc(`d${i}`, i === 0 ? 'Pending' : 'Ready'),
      );
      store.open('8f14e45f-ceea-467a-9575-1e6a1c0a5d01');
      http.expectOne('/api/folders/8f14e45f-ceea-467a-9575-1e6a1c0a5d01').flush(folder(true));
      http.expectOne(isList).flush(page(many.slice(0, 50), 80));
      store.loadMore();
      http
        .expectOne(isList)
        .flush({ items: many.slice(50), page: 2, pageSize: 50, totalCount: 80 });

      vi.advanceTimersByTime(POLL_FAST_MS);
      const poll = http.expectOne(isList);

      expect(poll.request.params.get('pageSize')).toBe('80');
      poll.flush(page(many, 80));
    });
  });

  describe('uploading', () => {
    const nextUpload = (http: HttpTestingController): Promise<TestRequest> =>
      vi.waitFor(() =>
        http.expectOne(
          (r) =>
            r.method === 'POST' &&
            r.url === '/api/folders/8f14e45f-ceea-467a-9575-1e6a1c0a5d01/documents',
        ),
      );

    it('refuses a non-PDF without sending anything', async () => {
      const { store, http } = setup();
      open(store, http, []);

      store.upload([new File(['hello'], 'notes.txt', { type: 'text/plain' })]);
      await vi.waitFor(() => expect(store.uploads()[0].state).toBe('failed'));

      expect(store.uploads()[0].error).toBe('“notes.txt” is not a PDF.');
      http.expectNone((r) => r.method === 'POST');
    });

    it('sends the file as multipart form data, shows progress, then lists the new document as Pending', async () => {
      const { store, http } = setup();
      open(store, http, [doc('old')]);

      store.upload([pdf('report.pdf')]);
      const request = await nextUpload(http);
      expect(request.request.body).toBeInstanceOf(FormData);
      expect((request.request.body as FormData).get('file')).toBeInstanceOf(File);
      expect(((request.request.body as FormData).get('file') as File).name).toBe('report.pdf');
      expect(request.request.reportProgress).toBe(true);
      expect(store.uploads()[0].state).toBe('uploading');

      request.event({ type: HttpEventType.UploadProgress, loaded: 25, total: 100 });
      expect(store.uploads()[0].progress).toBe(0.25);

      request.flush(doc('new', 'Pending', { fileName: 'report.pdf' }), {
        status: 201,
        statusText: 'Created',
      });

      expect(store.uploads()[0]).toMatchObject({ state: 'done', progress: 1 });
      expect(store.documents().map((d) => d.id)).toEqual(['new', 'old']);
      expect(store.documents()[0].status).toBe('Pending');
      expect(store.totalCount()).toBe(2);
    });

    it('sends files one at a time, in order', async () => {
      const { store, http } = setup();
      open(store, http, []);

      store.upload([pdf('first.pdf'), pdf('second.pdf')]);
      const first = await nextUpload(http);
      expect(store.uploads().map((u) => u.state)).toEqual(['uploading', 'queued']);
      http.expectNone((r) => r.method === 'POST'); // the second waits

      first.flush(doc('1', 'Pending'), { status: 201, statusText: 'Created' });
      const second = await nextUpload(http);
      expect(((second.request.body as FormData).get('file') as File).name).toBe('second.pdf');
      second.flush(doc('2', 'Pending'), { status: 201, statusText: 'Created' });

      await vi.waitFor(() => expect(store.uploads().map((u) => u.state)).toEqual(['done', 'done']));
    });

    it('shows the server message when it refuses a file, and goes on with the next one', async () => {
      const { store, http } = setup();
      open(store, http, []);

      store.upload([pdf('bad.pdf'), pdf('good.pdf')]);
      (await nextUpload(http)).flush(
        { detail: 'That file is not a readable PDF.' },
        { status: 400, statusText: 'Bad Request' },
      );
      (await nextUpload(http)).flush(doc('g', 'Pending'), { status: 201, statusText: 'Created' });

      await vi.waitFor(() =>
        expect(store.uploads().map((u) => u.state)).toEqual(['failed', 'done']),
      );
      expect(store.uploads()[0].error).toBe('That file is not a readable PDF.');
    });

    it('tells the user how long to wait when uploads are rate limited', async () => {
      const { store, http } = setup();
      open(store, http, []);

      store.upload([pdf()]);
      (await nextUpload(http)).flush(null, {
        status: 429,
        statusText: 'Too Many',
        headers: { 'Retry-After': '30' },
      });

      await vi.waitFor(() => expect(store.uploads()[0].state).toBe('failed'));
      expect(store.uploads()[0].error).toBe('Too many uploads. Try again in 30 seconds.');
    });

    it('cancels the running upload by aborting the request, and carries on with the queue', async () => {
      const { store, http } = setup();
      open(store, http, []);

      store.upload([pdf('big.pdf'), pdf('next.pdf')]);
      const first = await nextUpload(http);
      store.cancelUpload(store.uploads()[0].id);

      expect(first.cancelled).toBe(true);
      expect(store.uploads()[0].state).toBe('cancelled');
      const second = await nextUpload(http);
      second.flush(doc('n', 'Pending'), { status: 201, statusText: 'Created' });
      await vi.waitFor(() => expect(store.uploads()[1].state).toBe('done'));
    });

    it('cancels a queued file before it is ever sent', async () => {
      const { store, http } = setup();
      open(store, http, []);

      store.upload([pdf('one.pdf'), pdf('two.pdf')]);
      const first = await nextUpload(http);
      store.cancelUpload(store.uploads()[1].id);
      first.flush(doc('1', 'Pending'), { status: 201, statusText: 'Created' });

      await vi.waitFor(() => expect(store.uploads()[0].state).toBe('done'));
      expect(store.uploads()[1].state).toBe('cancelled');
      http.expectNone((r) => r.method === 'POST');
    });

    it('dismisses finished items but not one that is still in progress', async () => {
      const { store, http } = setup();
      open(store, http, []);
      store.upload([new File(['x'], 'a.txt', { type: 'text/plain' }), pdf('b.pdf')]);
      await vi.waitFor(() => expect(store.uploads()[0].state).toBe('failed'));
      const running = await nextUpload(http);

      store.dismissUpload(store.uploads()[0].id);
      store.dismissUpload(store.uploads()[0].id); // the running one

      expect(store.uploads().map((u) => u.fileName)).toEqual(['b.pdf']);
      running.flush(doc('b', 'Pending'), { status: 201, statusText: 'Created' });
    });

    it('aborts an upload that is still running when the page goes away', async () => {
      const { store, http } = setup();
      open(store, http, []);
      store.upload([pdf()]);
      const request = await nextUpload(http);

      TestBed.resetTestingModule();

      expect(request.cancelled).toBe(true);
    });
  });

  describe('deleting and reprocessing', () => {
    it('removes a deleted document from the list', () => {
      const { store, http } = setup();
      open(store, http, [doc('a'), doc('b')]);

      store.remove(store.documents()[0]);
      expect(store.busyIds().has('a')).toBe(true);
      http
        .expectOne((r) => r.method === 'DELETE' && r.url === '/api/documents/a')
        .flush(null, { status: 204, statusText: 'No Content' });

      expect(store.documents().map((d) => d.id)).toEqual(['b']);
      expect(store.totalCount()).toBe(1);
      expect(store.busyIds().size).toBe(0);
    });

    it('keeps the document and shows the server message when the delete is refused', () => {
      const { store, http } = setup();
      open(store, http, [doc('a')]);

      store.remove(store.documents()[0]);
      http
        .expectOne((r) => r.method === 'DELETE')
        .flush(
          { detail: 'You can only read this folder.' },
          { status: 403, statusText: 'Forbidden' },
        );

      expect(store.documents().map((d) => d.id)).toEqual(['a']);
      expect(store.actionError()).toBe('You can only read this folder.');
      expect(store.busyIds().size).toBe(0);
    });

    it('ignores a second click while the first is still running', () => {
      const { store, http } = setup();
      open(store, http, [doc('a')]);

      store.remove(store.documents()[0]);
      store.remove(store.documents()[0]);

      http
        .expectOne((r) => r.method === 'DELETE')
        .flush(null, { status: 204, statusText: 'No Content' });
    });

    it('marks a reprocessed document Pending and starts watching it', () => {
      vi.useFakeTimers();
      const { store, http } = setup();
      open(store, http, [doc('a', 'Failed', { errorCode: 'Document.Unreadable' })]);

      store.reprocess(store.documents()[0]);
      http
        .expectOne((r) => r.method === 'POST' && r.url === '/api/documents/a/reprocess')
        .flush(null, { status: 202, statusText: 'Accepted' });

      expect(store.documents()[0]).toMatchObject({ status: 'Pending', errorCode: null });
      vi.advanceTimersByTime(POLL_FAST_MS);
      http.expectOne(isList).flush(page([doc('a', 'Ready')]));
    });
  });
});
