import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import { MemoriesStore } from './memories.store';

/**
 * What `GET /api/me/memories` returns (plan M5). Defined here and not imported: the API client and its models are generated from the .NET
 * snapshot after the backend work, so these specs talk to the store through the URLs only.
 */
interface MemoryRow {
  id: string;
  text: string;
  createdAt: string;
}

const A = '8f14e45f-ceea-467a-9575-1e6a1c0a5d01';
const B = '9a24e45f-ceea-467a-9575-1e6a1c0a5d02';
const C = '7b34e45f-ceea-467a-9575-1e6a1c0a5d03';

const memory = (id: string, text: string, createdAt: string): MemoryRow => ({
  id,
  text,
  createdAt,
});
/** Oldest first, as the server sends them. */
const memories: MemoryRow[] = [
  memory(A, 'Prefers short answers', '2026-11-10T09:00:00Z'),
  memory(B, 'Works in the Pune office', '2026-11-12T09:00:00Z'),
  memory(C, 'Answer in Hindi when I write in Hindi', '2026-11-14T09:00:00Z'),
];

const LIST = '/api/me/memories';
const isDelete = (id: string) => (r: { method: string; url: string }) =>
  r.method === 'DELETE' && r.url === `/api/me/memories/${id}`;
const noContent = { status: 204, statusText: 'No Content' };
const ids = (rows: readonly { id: string }[]) => rows.map((row) => row.id);

function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      MemoriesStore,
    ],
  });
  return { store: TestBed.inject(MemoriesStore), http: TestBed.inject(HttpTestingController) };
}

/** A store that has loaded the three memories above. */
function loaded() {
  const { store, http } = setup();
  store.load();
  http.expectOne(LIST).flush(memories);
  return { store, http };
}

describe('MemoriesStore', () => {
  afterEach(() => {
    // Reset even when verify() throws: otherwise one failing test leaves the module instantiated and every later test fails with an unrelated message.
    try {
      TestBed.inject(HttpTestingController).verify();
    } finally {
      TestBed.resetTestingModule();
    }
  });

  describe('loading (A2)', () => {
    it('starts idle and asks the server for nothing until load() is called', () => {
      const { store, http } = setup();

      expect(store.status()).toBe('idle');
      expect(store.memories()).toEqual([]);
      expect(store.count()).toBe(0);
      expect(store.error()).toBeNull();
      http.expectNone(() => true);
    });

    it('says it is loading, then keeps the memories in the order the server sent them (oldest first)', () => {
      const { store, http } = setup();

      store.load();
      expect(store.status()).toBe('loading');
      http.expectOne(LIST).flush(memories);

      expect(store.status()).toBe('ready');
      expect(ids(store.memories())).toEqual([A, B, C]);
      expect(store.memories()[0]).toEqual(memories[0]);
      expect(store.error()).toBeNull();
    });

    it('counts the memories against a limit of 20', () => {
      const { store } = loaded();

      expect(store.count()).toBe(3);
      expect(store.limit()).toBe(20);
    });

    it('is ready, not failed, when the server has no memories for the person', () => {
      const { store, http } = setup();

      store.load();
      http.expectOne(LIST).flush([]);

      expect(store.status()).toBe('ready');
      expect(store.count()).toBe(0);
      expect(store.error()).toBeNull();
    });

    it("shows the server's own words when loading fails, and leaves nothing half loaded", () => {
      const { store, http } = setup();

      store.load();
      http
        .expectOne(LIST)
        .flush({ detail: 'Your memories are unavailable.' }, { status: 503, statusText: 'Down' });

      expect(store.status()).toBe('error');
      expect(store.error()).toBe('Your memories are unavailable.');
      expect(store.memories()).toEqual([]);
    });

    it('can be asked again after a failure (the retry button): the error clears at once and the list arrives', () => {
      const { store, http } = setup();
      store.load();
      http
        .expectOne(LIST)
        .flush({ detail: 'Your memories are unavailable.' }, { status: 503, statusText: 'Down' });

      store.load();
      expect(store.status()).toBe('loading');
      expect(store.error()).toBeNull();
      http.expectOne(LIST).flush(memories);

      expect(store.status()).toBe('ready');
      expect(ids(store.memories())).toEqual([A, B, C]);
    });
  });

  describe('a stale load answer (A2)', () => {
    /** Two loads in flight: the first is the older. An implementation may cancel the older request or just ignore its answer. */
    function twoLoads() {
      const { store, http } = setup();
      store.load();
      store.load();
      const requests = http.match(LIST);
      expect(requests).toHaveLength(2);
      const [older, newer] = requests;
      const answerOlder = (body: object | null, init?: { status: number; statusText: string }) => {
        if (!older.cancelled) {
          older.flush(body, init);
        }
      };
      return { store, newer, answerOlder };
    }

    it('is ignored when the newer load already answered with a list', () => {
      const { store, newer, answerOlder } = twoLoads();

      newer.flush([memories[2]]);
      answerOlder(memories); // the old list arrives late and must not replace the new one

      expect(ids(store.memories())).toEqual([C]);
      expect(store.status()).toBe('ready');
    });

    it('is ignored when the newer load failed: the failure stands and the old list does not come back', () => {
      const { store, newer, answerOlder } = twoLoads();

      newer.flush({ detail: 'Busy.' }, { status: 503, statusText: 'Down' });
      answerOlder(memories);

      expect(store.status()).toBe('error');
      expect(store.error()).toBe('Busy.');
      expect(store.memories()).toEqual([]);
    });

    it('does not turn a good newer list into an error when the older load fails late', () => {
      const { store, newer, answerOlder } = twoLoads();

      newer.flush(memories);
      answerOlder({ detail: 'Too late.' }, { status: 500, statusText: 'Error' });

      expect(store.status()).toBe('ready');
      expect(store.error()).toBeNull();
      expect(ids(store.memories())).toEqual([A, B, C]);
    });
  });

  describe('deleting (A2)', () => {
    it('removes a memory only after the server answers 204, and keeps the others in order', () => {
      const { store, http } = loaded();

      store.remove(B);
      expect(store.removingId()).toBe(B);
      expect(ids(store.memories())).toEqual([A, B, C]); // still listed while the server decides
      expect(store.count()).toBe(3);
      http.expectOne(isDelete(B)).flush(null, noContent);

      expect(ids(store.memories())).toEqual([A, C]);
      expect(store.count()).toBe(2);
      expect(store.removingId()).toBeNull();
      expect(store.error()).toBeNull();
      expect(store.status()).toBe('ready');
    });

    it('treats a 404 as already gone: the row is removed and there is no error (somebody else’s memory looks the same, the server tells nobody which)', () => {
      const { store, http } = loaded();

      store.remove(B);
      http
        .expectOne(isDelete(B))
        .flush({ detail: 'That memory was not found.' }, { status: 404, statusText: 'Not Found' });

      expect(ids(store.memories())).toEqual([A, C]);
      expect(store.error()).toBeNull();
      expect(store.removingId()).toBeNull();
      expect(store.status()).toBe('ready');
    });

    it("keeps the row and shows the server's words when the delete fails, and stays a list (not the load error state)", () => {
      const { store, http } = loaded();

      store.remove(B);
      http
        .expectOne(isDelete(B))
        .flush({ detail: 'Deleting is unavailable.' }, { status: 503, statusText: 'Down' });

      expect(ids(store.memories())).toEqual([A, B, C]);
      expect(store.error()).toBe('Deleting is unavailable.');
      expect(store.status()).toBe('ready');
      expect(store.removingId()).toBeNull();
    });

    it('keeps the row and says the server could not be reached when the network fails', () => {
      const { store, http } = loaded();

      store.remove(B);
      http.expectOne(isDelete(B)).error(new ProgressEvent('error'));

      expect(ids(store.memories())).toEqual([A, B, C]);
      expect(store.error()).toContain('could not be reached');
      expect(store.removingId()).toBeNull();
    });

    it('lets the person try again after a failure, and the error is gone once it works', () => {
      const { store, http } = loaded();
      store.remove(B);
      http
        .expectOne(isDelete(B))
        .flush({ detail: 'Deleting is unavailable.' }, { status: 503, statusText: 'Down' });

      store.remove(B);
      http.expectOne(isDelete(B)).flush(null, noContent);

      expect(ids(store.memories())).toEqual([A, C]);
      expect(store.error()).toBeNull();
    });

    it('sends one delete for a memory however many times it is asked while the first is on its way (a double click)', () => {
      const { store, http } = loaded();

      store.remove(B);
      store.remove(B);

      http.expectOne(isDelete(B)).flush(null, noContent); // expectOne fails on a second request
      expect(ids(store.memories())).toEqual([A, C]);
    });

    it('deletes the last memory too, and the list is then empty and ready', () => {
      const { store, http } = setup();
      store.load();
      http.expectOne(LIST).flush([memories[0]]);

      store.remove(A);
      http.expectOne(isDelete(A)).flush(null, noContent);

      expect(store.memories()).toEqual([]);
      expect(store.count()).toBe(0);
      expect(store.status()).toBe('ready');
    });

    it('clears an earlier delete error when the list is loaded again', () => {
      const { store, http } = loaded();
      store.remove(B);
      http
        .expectOne(isDelete(B))
        .flush({ detail: 'Deleting is unavailable.' }, { status: 503, statusText: 'Down' });

      store.load();
      expect(store.error()).toBeNull();
      http.expectOne(LIST).flush(memories);

      expect(ids(store.memories())).toEqual([A, B, C]);
    });

    it.each(['../../admin/users', '..%2F..%2Fadmin', 'abc', ''])(
      'asks the server nothing for the id "%s": only a GUID goes into the path',
      (id) => {
        const { store, http } = loaded();

        store.remove(id);

        http.expectNone(() => true);
        expect(ids(store.memories())).toEqual([A, B, C]);
      },
    );
  });
});
