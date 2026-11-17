import { Injectable, inject, signal } from '@angular/core';
import { FoldersService as FoldersApi } from '../../../core/api/generated/folders/folders.service';
import { ApiError, messageOf } from '../../../core/http/api-error';
import type { FolderSummary } from '../../../shared/api/models';

/** The folders the signed-in user may see, and (Admin) creating one. Provided by the page, so it lives and dies with it. */
@Injectable()
export class FoldersStore {
  private readonly api = inject(FoldersApi);

  readonly folders = signal<readonly FolderSummary[]>([]);
  readonly loading = signal(false);
  readonly error = signal<string | null>(null);

  readonly creating = signal(false);
  readonly createError = signal<string | null>(null);

  load(): void {
    this.loading.set(true);
    this.error.set(null);
    this.api.listMyFolders().subscribe({
      next: (folders) => {
        this.folders.set(sortByName(folders));
        this.loading.set(false);
      },
      error: (failure: unknown) => {
        this.error.set(messageOf(failure));
        this.loading.set(false);
      },
    });
  }

  /** Admin only: the server refuses anybody else with 403, whatever the page shows. `onCreated` runs on success (to reset the form). */
  create(name: string, description: string, onCreated: () => void): void {
    if (this.creating()) {
      return;
    }

    this.creating.set(true);
    this.createError.set(null);
    this.api.createFolder({ name: name.trim(), description: description.trim() }).subscribe({
      next: (folder) => {
        this.folders.update((current) => sortByName([...current, folder]));
        this.creating.set(false);
        onCreated();
      },
      error: (failure: unknown) => {
        this.createError.set(fieldMessage(failure));
        this.creating.set(false);
      },
    });
  }
}

function sortByName(folders: readonly FolderSummary[]): readonly FolderSummary[] {
  return [...folders].sort((a, b) =>
    a.name.localeCompare(b.name, undefined, { sensitivity: 'base' }),
  );
}

/** A validation problem names the field; keep that, it is what the person needs to fix. */
function fieldMessage(failure: unknown): string {
  if (failure instanceof ApiError && failure.fieldErrors !== null) {
    const first = Object.values(failure.fieldErrors).flat()[0];
    if (first !== undefined) {
      return first;
    }
  }

  return messageOf(failure);
}
