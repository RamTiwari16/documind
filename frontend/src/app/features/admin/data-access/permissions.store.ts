import { Injectable, computed, inject, signal } from '@angular/core';
import { forkJoin } from 'rxjs';
import { AdminUsersService as UsersApi } from '../../../core/api/generated/admin-users/admin-users.service';
import { FoldersService as FoldersApi } from '../../../core/api/generated/folders/folders.service';
import { messageOf } from '../../../core/http/api-error';
import type {
  FolderAccessLevel,
  FolderGrantEntry,
  FolderSummary,
  UserProfile,
} from '../../../shared/api/models';

/** The users that can be offered. The list endpoint pages; one page of this size is the most the picker shows. */
const USER_PICKER_SIZE = 200;

export interface GrantRow {
  readonly userId: string;
  readonly email: string;
  readonly displayName: string;
  readonly access: FolderAccessLevel;
}

/**
 * Admin: who may read or write each folder. The server takes the **whole** set at once (PUT replaces it), so this keeps a draft, shows
 * whether it differs from what is saved, and sends all of it on Save. An empty draft is a real instruction ("nobody"), so Save of an
 * emptied folder is allowed but only after the page has asked the Admin to confirm.
 */
@Injectable()
export class PermissionsStore {
  private readonly foldersApi = inject(FoldersApi);
  private readonly usersApi = inject(UsersApi);

  readonly folders = signal<readonly FolderSummary[]>([]);
  readonly users = signal<readonly UserProfile[]>([]);
  readonly loading = signal(false);
  readonly error = signal<string | null>(null);

  readonly folderId = signal<string | null>(null);
  readonly draft = signal<readonly GrantRow[]>([]);
  private readonly saved = signal<readonly GrantRow[]>([]);
  readonly grantsLoading = signal(false);
  readonly saving = signal(false);
  readonly saveError = signal<string | null>(null);
  readonly justSaved = signal(false);

  readonly dirty = computed(() => !sameGrants(this.draft(), this.saved()));
  /** Users that can still be added: everybody who has no grant in the draft. */
  readonly addable = computed(() => {
    const taken = new Set(this.draft().map((g) => g.userId));
    return this.users().filter((u) => !taken.has(u.id));
  });

  load(): void {
    this.loading.set(true);
    this.error.set(null);
    forkJoin({
      folders: this.foldersApi.listMyFolders(),
      users: this.usersApi.listUsers({ page: 1, pageSize: USER_PICKER_SIZE }),
    }).subscribe({
      next: ({ folders, users }) => {
        this.folders.set(
          [...folders].sort((a, b) =>
            a.name.localeCompare(b.name, undefined, { sensitivity: 'base' }),
          ),
        );
        this.users.set(users.items);
        this.loading.set(false);
      },
      error: (failure: unknown) => {
        this.error.set(messageOf(failure));
        this.loading.set(false);
      },
    });
  }

  selectFolder(id: string | null): void {
    this.folderId.set(id);
    this.draft.set([]);
    this.saved.set([]);
    this.saveError.set(null);
    this.justSaved.set(false);
    if (id === null) {
      return;
    }

    this.grantsLoading.set(true);
    this.foldersApi.getFolderPermissions(id).subscribe({
      next: (grants) => {
        if (this.folderId() !== id) {
          return;
        }

        const rows = grants.map(toRow);
        this.draft.set(rows);
        this.saved.set(rows);
        this.grantsLoading.set(false);
      },
      error: (failure: unknown) => {
        if (this.folderId() === id) {
          this.saveError.set(messageOf(failure));
          this.grantsLoading.set(false);
        }
      },
    });
  }

  add(userId: string, access: FolderAccessLevel): void {
    const user = this.users().find((u) => u.id === userId);
    if (user === undefined || this.draft().some((g) => g.userId === userId)) {
      return;
    }

    this.justSaved.set(false);
    this.draft.update((rows) => [
      ...rows,
      { userId, email: user.email, displayName: user.displayName, access },
    ]);
  }

  setAccess(userId: string, access: FolderAccessLevel): void {
    this.justSaved.set(false);
    this.draft.update((rows) => rows.map((g) => (g.userId === userId ? { ...g, access } : g)));
  }

  remove(userId: string): void {
    this.justSaved.set(false);
    this.draft.update((rows) => rows.filter((g) => g.userId !== userId));
  }

  /** Back to what the server has. */
  discard(): void {
    this.draft.set(this.saved());
    this.saveError.set(null);
  }

  save(): void {
    const id = this.folderId();
    if (id === null || this.saving() || !this.dirty()) {
      return;
    }

    const sent = this.draft();
    this.saving.set(true);
    this.saveError.set(null);
    this.foldersApi
      .setFolderPermissions(id, {
        grants: sent.map((g) => ({ userId: g.userId, access: g.access })),
      })
      .subscribe({
        complete: () => {
          this.saved.set(sent);
          this.saving.set(false);
          this.justSaved.set(true);
        },
        error: (failure: unknown) => {
          this.saveError.set(messageOf(failure));
          this.saving.set(false);
        },
      });
  }
}

const toRow = (grant: FolderGrantEntry): GrantRow => ({
  userId: grant.userId,
  email: grant.email,
  displayName: grant.displayName,
  access: grant.access,
});

function sameGrants(a: readonly GrantRow[], b: readonly GrantRow[]): boolean {
  if (a.length !== b.length) {
    return false;
  }

  const other = new Map(b.map((g) => [g.userId, g.access]));
  return a.every((g) => other.get(g.userId) === g.access);
}
