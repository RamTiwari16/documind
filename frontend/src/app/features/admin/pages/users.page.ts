import { ChangeDetectionStrategy, Component, inject, viewChild } from '@angular/core';
import { MatDialog } from '@angular/material/dialog';
import { MatProgressBar } from '@angular/material/progress-bar';
import { AuthSession } from '../../../core/auth/auth-session';
import type { CreateUserRequest } from '../../../shared/api/models';
import { confirm } from '../../../shared/ui/confirm-dialog.component';
import { PagerComponent } from '../../../shared/ui/pager.component';
import { UsersStore } from '../data-access/users.store';
import { RoleChange, UserTableComponent } from '../ui/user-table.component';
import { UserCreateFormComponent } from '../ui/user-create-form.component';

/** Admin: the users. The route needs the Admin role and so does every call (the server answers 403 to anyone else). */
@Component({
  selector: 'app-users-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [UsersStore],
  imports: [MatProgressBar, PagerComponent, UserTableComponent, UserCreateFormComponent],
  template: `
    <section class="page">
      <div class="page-header">
        <h1>Users</h1>
      </div>

      @if (store.loading()) {
        <mat-progress-bar mode="indeterminate" aria-label="Loading users" />
      }
      @if (store.error(); as message) {
        <p class="error-text" role="alert">{{ message }}</p>
      }
      @if (store.actionError(); as message) {
        <p class="error-text" role="alert">{{ message }}</p>
      }

      <app-user-table
        [users]="store.users()"
        [currentUserId]="session.user()?.id ?? null"
        [busyIds]="store.busyIds()"
        (roleChange)="askToChangeRole($event)"
      />
      <app-pager
        [page]="store.page()"
        [pageCount]="store.pageCount()"
        (pageChange)="store.load($event)"
      />

      <h2 id="new-user">New user</h2>
      <app-user-create-form
        [busy]="store.creating()"
        [error]="store.createError()"
        (created)="create($event)"
      />
    </section>
  `,
})
export class UsersPage {
  protected readonly store = inject(UsersStore);
  protected readonly session = inject(AuthSession);
  private readonly dialog = inject(MatDialog);
  private readonly form = viewChild(UserCreateFormComponent);

  constructor() {
    this.store.load(1);
  }

  protected create(request: CreateUserRequest): void {
    this.store.create(request, () => this.form()?.reset());
  }

  /** Changing a role ends that person's sessions at once (ADR-002), so it is confirmed, with a warning when it is the Admin's own. */
  protected askToChangeRole(change: RoleChange): void {
    const own = change.user.id === this.session.user()?.id;
    confirm(this.dialog, {
      title: `Make ${change.user.displayName} a ${change.role}?`,
      message: own
        ? 'This is your own account. You will be signed out at once and will have the new role when you sign in again.'
        : `${change.user.displayName} will be signed out of every session now, and will have the new role when they sign in again.`,
      confirmLabel: 'Change role',
    }).subscribe((confirmed) => {
      if (confirmed) {
        this.store.changeRole(change.user, change.role);
      }
    });
  }
}
