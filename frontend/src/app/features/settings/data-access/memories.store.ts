import { Injectable, computed, inject, signal } from '@angular/core';
import { Subscription } from 'rxjs';
import { MemoriesService as MemoriesApi } from '../../../core/api/generated/memories/memories.service';
import { messageOf, statusOf } from '../../../core/http/api-error';
import type { MemoryItem } from '../../../shared/api/models';
import { isGuid } from '../../../shared/util/guid';

/** How many memories a person can have (the server enforces it: the assistant refuses to save a 21st). Shown as "n of 20". */
export const MEMORY_LIMIT = 20;

export type MemoriesStatus = 'idle' | 'loading' | 'ready' | 'error';

/**
 * What the assistant remembers about the signed-in person: listing and deleting only. Memories are made in the chat, when the person asks
 * for one, so there is nothing to create here. Provided by the page, so a load in flight ends with it.
 */
@Injectable()
export class MemoriesStore {
  private readonly api = inject(MemoriesApi);
  private loadRequest: Subscription | null = null;

  readonly memories = signal<readonly MemoryItem[]>([]);
  /** `error` is a failed load (nothing to show); a failed delete leaves this at `ready` and only sets `error`. */
  readonly status = signal<MemoriesStatus>('idle');
  readonly error = signal<string | null>(null);
  readonly removingId = signal<string | null>(null);

  readonly count = computed(() => this.memories().length);
  readonly limit = signal(MEMORY_LIMIT).asReadonly();

  load(): void {
    // Only the newest answer counts: an older request that is still on its way is cancelled, and cannot overwrite what a newer one found.
    this.loadRequest?.unsubscribe();
    this.status.set('loading');
    this.error.set(null);
    const request: Subscription = this.api.listMyMemories().subscribe({
      next: (memories) => {
        this.memories.set(memories);
        this.status.set('ready');
      },
      error: (failure: unknown) => {
        this.memories.set([]);
        this.error.set(messageOf(failure));
        this.status.set('error');
      },
    });
    this.loadRequest = request;
  }

  /** The row goes only once the server has answered. A 404 means it is already gone (it also looks like this for somebody else's memory). */
  remove(id: string): void {
    // The id goes into the URL path: only a GUID may. One delete at a time (a double click sends one request).
    if (!isGuid(id) || this.removingId() !== null) {
      return;
    }

    this.removingId.set(id);
    this.error.set(null);
    this.api.deleteMyMemory(id).subscribe({
      next: () => this.removed(id),
      error: (failure: unknown) => {
        if (statusOf(failure) === 404) {
          this.removed(id);
          return;
        }

        this.error.set(messageOf(failure));
        this.removingId.set(null);
      },
    });
  }

  private removed(id: string): void {
    this.memories.update((current) => current.filter((memory) => memory.id !== id));
    this.removingId.set(null);
  }
}
