import { Injectable, computed, inject, signal } from '@angular/core';
import type { Subscription } from 'rxjs';
import { AdminUsersService as UsersApi } from '../../../core/api/generated/admin-users/admin-users.service';
import { ApiError, messageOf } from '../../../core/http/api-error';
import type { CreateUserRequest, Role, UserProfile } from '../../../shared/api/models';

export const USERS_PAGE_SIZE = 50;

/** Admin: the users, creating one and changing a role. Every call is Admin-only on the server (403 otherwise), whatever the screen shows. */
@Injectable()
export class UsersStore {
  private readonly api = inject(UsersApi);

  readonly users = signal<readonly UserProfile[]>([]);
  readonly page = signal(1);
  readonly totalCount = signal(0);
  readonly loading = signal(false);
  readonly error = signal<string | null>(null);

  readonly creating = signal(false);
  readonly createError = signal<string | null>(null);
  readonly busyIds = signal<ReadonlySet<string>>(new Set());
  readonly actionError = signal<string | null>(null);
  readonly pageCount = computed(() => Math.max(1, Math.ceil(this.totalCount() / USERS_PAGE_SIZE)));

  /** Only the newest request may answer: an older one that arrives late would show another page's rows under this page's number. */
  private loadingRequest: Subscription | null = null;

  load(page = this.page()): void {
    this.loadingRequest?.unsubscribe();
    this.loading.set(true);
    this.error.set(null);
    this.loadingRequest = this.api.listUsers({ page, pageSize: USERS_PAGE_SIZE }).subscribe({
      next: (result) => {
        this.users.set(result.items);
        this.page.set(result.page);
        this.totalCount.set(result.totalCount);
        this.loading.set(false);
      },
      error: (failure: unknown) => {
        this.error.set(messageOf(failure));
        this.loading.set(false);
      },
    });
  }

  create(request: CreateUserRequest, onCreated: () => void): void {
    if (this.creating()) {
      return;
    }

    this.creating.set(true);
    this.createError.set(null);
    this.api.createUser(request).subscribe({
      next: () => {
        this.creating.set(false);
        onCreated();
        this.load(this.page());
      },
      error: (failure: unknown) => {
        this.createError.set(fieldMessage(failure));
        this.creating.set(false);
      },
    });
  }

  /**
   * Changes a role. On the server this also ends that user's sessions at once (ADR-002), so the new role is effective on their next call.
   * Nothing on screen changes until the server says yes.
   */
  changeRole(user: UserProfile, role: Role): void {
    if (this.busyIds().has(user.id) || user.role === role) {
      return;
    }

    this.setBusy(user.id, true);
    this.actionError.set(null);
    this.api.changeUserRole(user.id, { role }).subscribe({
      complete: () => {
        this.users.update((list) => list.map((u) => (u.id === user.id ? { ...u, role } : u)));
        this.setBusy(user.id, false);
      },
      error: (failure: unknown) => {
        this.actionError.set(messageOf(failure));
        this.setBusy(user.id, false);
      },
    });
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
}

/** A validation problem names the field; show the first thing that needs fixing. */
function fieldMessage(failure: unknown): string {
  if (failure instanceof ApiError && failure.fieldErrors !== null) {
    const first = Object.values(failure.fieldErrors).flat()[0];
    if (first !== undefined) {
      return first;
    }
  }

  return messageOf(failure);
}
