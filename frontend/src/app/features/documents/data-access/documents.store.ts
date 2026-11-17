import { HttpEventType } from '@angular/common/http';
import { DOCUMENT } from '@angular/common';
import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { Observable, Subscription, forkJoin } from 'rxjs';
import { DocumentsService as DocumentsApi } from '../../../core/api/generated/documents/documents.service';
import { FoldersService as FoldersApi } from '../../../core/api/generated/folders/folders.service';
import { ApiError, messageOf } from '../../../core/http/api-error';
import type { DocumentSummary, FolderDetail } from '../../../shared/api/models';
import { isGuid } from '../../../shared/util/guid';
import { validatePdf } from './upload-validation';

export const PAGE_SIZE = 50;
export const MAX_PAGE_SIZE = 200;
/** Status polling (A13): quick for the first half minute (a small PDF is ready in seconds), then gentler. */
/** At most this many files wait in the upload queue (a folder of hundreds dropped by mistake is refused, not queued). */
export const MAX_QUEUED_UPLOADS = 50;
export const POLL_FAST_MS = 2_000;
export const POLL_SLOW_MS = 5_000;
export const FAST_PHASE_MS = 30_000;

export type UploadState = 'queued' | 'uploading' | 'done' | 'failed' | 'cancelled';

export interface UploadItem {
  readonly id: number;
  readonly fileName: string;
  readonly state: UploadState;
  /** 0 to 1. */
  readonly progress: number;
  readonly error: string | null;
}

/** Waiting for the worker: the document is not searchable yet. */
export const isInFlight = (document: DocumentSummary): boolean =>
  document.status === 'Pending' || document.status === 'Processing';

/**
 * One folder's documents: the list, uploads (one at a time, with progress) and live status. Provided by the page, so it, its timer and
 * any running upload end with the page. Everything the user may or may not do is decided by the server; `canWrite` only decides what
 * the screen offers (the folder detail says whether the caller has Write access).
 */
@Injectable()
export class DocumentsStore {
  private readonly documentsApi = inject(DocumentsApi);
  private readonly foldersApi = inject(FoldersApi);
  private readonly dom = inject(DOCUMENT);

  private folderId: string | null = null;
  private pollTimer: ReturnType<typeof setTimeout> | null = null;
  private watchStartedAt: number | null = null;
  private disposed = false;
  private nextUploadId = 0;
  private readonly queue: { id: number; file: File }[] = [];
  /** Deleted during this visit: a poll or a page that was already on its way must not bring them back. */
  private readonly removedIds = new Set<string>();
  /** Added by an upload during this visit: a poll that was asked before the upload finished must not hide them. */
  private readonly addedDocuments = new Map<
    string,
    { readonly document: DocumentSummary; readonly afterRequest: number }
  >();
  /** Counts the polls started; an uploaded document records how many had started when its upload finished. */
  private pollsStarted = 0;
  private draining = false;
  private active: { id: number; subscription: Subscription; finish: () => void } | null = null;

  readonly folder = signal<FolderDetail | null>(null);
  readonly documents = signal<readonly DocumentSummary[]>([]);
  readonly totalCount = signal(0);
  readonly loading = signal(false);
  readonly loadingMore = signal(false);
  readonly error = signal<string | null>(null);
  readonly actionError = signal<string | null>(null);
  readonly uploads = signal<readonly UploadItem[]>([]);
  readonly busyIds = signal<ReadonlySet<string>>(new Set());

  readonly canWrite = computed(() => this.folder()?.canWrite ?? false);
  readonly hasInFlight = computed(() => this.documents().some(isInFlight));
  readonly hasMore = computed(() => this.documents().length < this.totalCount());

  private readonly onVisibility = (): void => {
    // Coming back to the tab: do not wait out the timer.
    if (!this.dom.hidden && this.pollTimer !== null) {
      this.stopTimer();
      this.poll();
    }
  };

  constructor() {
    this.dom.addEventListener('visibilitychange', this.onVisibility);
    inject(DestroyRef).onDestroy(() => this.dispose());
  }

  open(folderId: string): void {
    this.stopTimer();
    this.watchStartedAt = null;
    this.cancelAllUploads(); // files chosen for another folder must never be sent to this one
    this.removedIds.clear();
    this.addedDocuments.clear();
    this.folderId = folderId;
    this.folder.set(null);
    this.documents.set([]);
    this.totalCount.set(0);
    this.error.set(null);
    this.actionError.set(null);

    if (!isGuid(folderId)) {
      // It comes from the address bar: not a GUID cannot be a folder, and the id would go into a URL path.
      this.loading.set(false);
      this.error.set('That folder was not found.');
      return;
    }

    this.loading.set(true);

    forkJoin({
      folder: this.foldersApi.getFolder(folderId),
      page: this.documentsApi.listFolderDocuments(folderId, { page: 1, pageSize: PAGE_SIZE }),
    }).subscribe({
      next: ({ folder, page }) => {
        if (this.folderId !== folderId) {
          return;
        }

        this.folder.set(folder);
        this.documents.set(page.items);
        this.totalCount.set(page.totalCount);
        this.loading.set(false);
        this.watch();
      },
      error: (failure: unknown) => {
        if (this.folderId === folderId) {
          this.error.set(messageOf(failure));
          this.loading.set(false);
        }
      },
    });
  }

  loadMore(): void {
    const folderId = this.folderId;
    if (folderId === null || this.loadingMore() || !this.hasMore()) {
      return;
    }

    this.loadingMore.set(true);
    const page = Math.floor(this.documents().length / PAGE_SIZE) + 1;
    this.documentsApi.listFolderDocuments(folderId, { page, pageSize: PAGE_SIZE }).subscribe({
      next: (result) => {
        const known = new Set(this.documents().map((d) => d.id));
        this.documents.update((current) => [
          ...current,
          ...result.items.filter((d) => !known.has(d.id) && !this.removedIds.has(d.id)),
        ]);
        this.totalCount.set(result.totalCount);
        this.loadingMore.set(false);
        this.watch();
      },
      error: (failure: unknown) => {
        this.actionError.set(messageOf(failure));
        this.loadingMore.set(false);
      },
    });
  }

  /** Queues the files; they are sent one at a time. */
  upload(files: readonly File[]): void {
    for (const file of files) {
      if (this.queue.length >= MAX_QUEUED_UPLOADS) {
        this.actionError.set(
          `Too many files at once. Up to ${MAX_QUEUED_UPLOADS} can wait; the rest were not added.`,
        );
        break;
      }

      const id = ++this.nextUploadId;
      this.uploads.update((items) => [
        ...items,
        { id, fileName: file.name, state: 'queued', progress: 0, error: null },
      ]);
      this.queue.push({ id, file });
    }

    void this.drain();
  }

  cancelUpload(id: number): void {
    const queued = this.queue.findIndex((entry) => entry.id === id);
    if (queued >= 0) {
      this.queue.splice(queued, 1);
      this.patchUpload(id, { state: 'cancelled' });
    } else if (this.active?.id === id) {
      this.patchUpload(id, { state: 'cancelled' });
      this.active.subscription.unsubscribe(); // aborts the request in the browser
      this.active.finish();
    }
  }

  dismissUpload(id: number): void {
    this.uploads.update((items) =>
      items.filter(
        (item) => item.id !== id || item.state === 'uploading' || item.state === 'queued',
      ),
    );
  }

  private cancelAllUploads(): void {
    for (const entry of this.queue.splice(0)) {
      this.patchUpload(entry.id, { state: 'cancelled' });
    }

    if (this.active !== null) {
      this.patchUpload(this.active.id, { state: 'cancelled' });
      this.active.subscription.unsubscribe();
      this.active.finish();
    }

    this.uploads.set([]);
  }

  remove(document: DocumentSummary): void {
    this.runOn(
      document,
      () => this.documentsApi.deleteDocument(document.id),
      () => {
        this.removedIds.add(document.id);
        this.documents.update((current) => current.filter((d) => d.id !== document.id));
        this.totalCount.update((n) => Math.max(0, n - 1));
      },
    );
  }

  reprocess(document: DocumentSummary): void {
    this.runOn(
      document,
      () => this.documentsApi.reprocessDocument(document.id),
      () => {
        this.documents.update((current) =>
          current.map((d) =>
            d.id === document.id ? { ...d, status: 'Pending', errorCode: null } : d,
          ),
        );
        this.watch();
      },
    );
  }

  private runOn(
    document: DocumentSummary,
    call: () => Observable<unknown>,
    onSuccess: () => void,
  ): void {
    if (this.busyIds().has(document.id)) {
      return;
    }

    this.setBusy(document.id, true);
    this.actionError.set(null);
    call().subscribe({
      complete: () => {
        this.setBusy(document.id, false);
        onSuccess();
      },
      error: (failure: unknown) => {
        this.setBusy(document.id, false);
        this.actionError.set(messageOf(failure));
      },
    });
  }

  private async drain(): Promise<void> {
    if (this.draining) {
      return;
    }

    this.draining = true;
    try {
      for (
        let next = this.queue.shift();
        next !== undefined && !this.disposed;
        next = this.queue.shift()
      ) {
        await this.uploadOne(next.id, next.file);
      }
    } finally {
      this.draining = false;
    }
  }

  private async uploadOne(id: number, file: File): Promise<void> {
    const folderId = this.folderId;
    const problem = await validatePdf(file);
    if (this.disposed) {
      return; // the page went away while the file was being checked: nothing is sent
    }

    if (problem !== null || folderId === null) {
      this.patchUpload(id, { state: 'failed', error: problem ?? 'Open a folder first.' });
      return;
    }

    this.patchUpload(id, { state: 'uploading' });
    await new Promise<void>((resolve) => {
      let finished = false;
      const finish = (): void => {
        if (!finished) {
          finished = true;
          this.active = null;
          resolve();
        }
      };
      const subscription = this.documentsApi
        .uploadDocument(folderId, { file }, { observe: 'events', reportProgress: true })
        .subscribe({
          next: (event) => {
            if (event.type === HttpEventType.UploadProgress && event.total) {
              this.patchUpload(id, { progress: Math.min(1, event.loaded / event.total) });
            } else if (event.type === HttpEventType.Response && event.body) {
              if (this.folderId !== folderId) {
                return; // the page moved to another folder while this was uploading: it is not that folder's document
              }

              const created = event.body as DocumentSummary;
              this.addedDocuments.set(created.id, {
                document: created,
                afterRequest: this.pollsStarted,
              });
              this.documents.update((current) => [
                created,
                ...current.filter((d) => d.id !== created.id),
              ]);
              this.totalCount.update((n) => n + 1);
              this.patchUpload(id, { state: 'done', progress: 1 });
              this.watch();
            }
          },
          error: (failure: unknown) => {
            this.patchUpload(id, { state: 'failed', error: uploadMessage(failure) });
            finish();
          },
          complete: finish,
        });
      this.active = { id, subscription, finish };
      if (finished) {
        this.active = null;
      }
    });
  }

  /** Polls while any document is waiting for the worker (A13). */
  private watch(): void {
    if (this.disposed || this.pollTimer !== null || !this.hasInFlight()) {
      return;
    }

    this.watchStartedAt ??= Date.now();
    const delay = Date.now() - this.watchStartedAt < FAST_PHASE_MS ? POLL_FAST_MS : POLL_SLOW_MS;
    this.pollTimer = setTimeout(() => {
      this.pollTimer = null;
      this.poll();
    }, delay);
  }

  private poll(): void {
    const folderId = this.folderId;
    if (this.disposed || folderId === null) {
      return;
    }

    if (this.dom.hidden) {
      this.watch(); // no request while nobody is looking; the visibility handler polls at once on return
      return;
    }

    const pageSize = Math.min(MAX_PAGE_SIZE, Math.max(PAGE_SIZE, this.documents().length));
    const started = ++this.pollsStarted;
    this.documentsApi.listFolderDocuments(folderId, { page: 1, pageSize }).subscribe({
      next: (page) => {
        if (this.folderId !== folderId) {
          return;
        }

        this.mergePoll(page.items, page.totalCount, pageSize, started);
        if (!this.hasInFlight()) {
          this.watchStartedAt = null;
        }

        this.watch();
      },
      error: (failure: unknown) => {
        if (failure instanceof ApiError && (failure.status === 403 || failure.status === 404)) {
          // Access was taken away or the folder is gone: stop asking and say so.
          this.error.set(failure.message);
          return;
        }

        this.watch(); // a blip: try again at the next tick
      },
    });
  }

  /**
   * A poll sees the first `pageSize` documents. When that is everything, it replaces the list. When the list is longer (the reader pressed
   * "Show more"), it must not cut the list back: it updates the documents it saw, adds new ones at the top, and leaves the rest alone.
   * Whatever was deleted here during this visit stays deleted, even if the poll's answer was already on its way.
   * `started` is this poll's number: a document this visit uploaded stays in the list when a poll asked BEFORE the upload finished does not
   * list it yet, but a poll asked after it is the authority: a document it does not list is gone (somebody else deleted it), and must not
   * stay as a "Processing" row that keeps the page polling. (A long list cannot say that: the poll saw only part of it.)
   */
  private mergePoll(
    items: readonly DocumentSummary[],
    totalCount: number,
    pageSize: number,
    started: number,
  ): void {
    const seen = items.filter((d) => !this.removedIds.has(d.id));
    if (totalCount <= pageSize) {
      const listed = new Set(seen.map((d) => d.id));
      const mine: DocumentSummary[] = [];
      for (const [id, entry] of this.addedDocuments) {
        if (listed.has(id) || this.removedIds.has(id)) {
          continue;
        }

        if (started > entry.afterRequest) {
          this.addedDocuments.delete(id);
        } else {
          mine.push(entry.document);
        }
      }

      this.documents.set([...mine, ...seen]);
    } else {
      const known = new Set(this.documents().map((d) => d.id));
      const byId = new Map(seen.map((d) => [d.id, d]));
      this.documents.set([
        ...seen.filter((d) => !known.has(d.id)),
        ...this.documents().map((d) => byId.get(d.id) ?? d),
      ]);
    }

    this.totalCount.set(totalCount);
  }

  private patchUpload(id: number, patch: Partial<UploadItem>): void {
    this.uploads.update((items) =>
      items.map((item) => (item.id === id ? { ...item, ...patch } : item)),
    );
  }

  private setBusy(id: string, busy: boolean): void {
    this.busyIds.update((current) => {
      const next = new Set(current);
      if (busy) {
        next.add(id);
      } else {
        next.delete(id);
      }

      return next;
    });
  }

  private stopTimer(): void {
    if (this.pollTimer !== null) {
      clearTimeout(this.pollTimer);
      this.pollTimer = null;
    }
  }

  private dispose(): void {
    this.disposed = true;
    this.stopTimer();
    this.queue.length = 0;
    this.active?.subscription.unsubscribe();
    this.active?.finish();
    this.dom.removeEventListener('visibilitychange', this.onVisibility);
  }
}

/** A 413/429 deserves its own words; everything else is the server's message. */
function uploadMessage(failure: unknown): string {
  if (failure instanceof ApiError && failure.status === 429) {
    return failure.retryAfterSeconds === null
      ? 'Too many uploads. Wait a moment and try again.'
      : `Too many uploads. Try again in ${failure.retryAfterSeconds} seconds.`;
  }

  return messageOf(failure);
}
