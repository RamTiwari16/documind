import { ChangeDetectionStrategy, Component, computed, inject, viewChild } from '@angular/core';
import { MatDialog } from '@angular/material/dialog';
import { MatProgressBar } from '@angular/material/progress-bar';
import { AuthSession } from '../../../core/auth/auth-session';
import type { CreateUserRequest, Role } from '../../../shared/api/models';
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
      <header class="dm-head">
        <div>
          <p class="dm-caption">Administration</p>
          <h1>Users</h1>
          <p class="dm-sub">
            Who can sign in, and what each person may do. A role change signs that person out at
            once.
          </p>
        </div>
        <div class="dm-stats" [attr.aria-label]="statsLabel()" role="group">
          @for (stat of stats(); track stat.role; let n = $index) {
            <div class="dm-stat" [style.--n]="n">
              <span class="dm-caption">{{ stat.role }}s</span>
              <b>{{ stat.count }}</b>
              <div class="dm-bar" aria-hidden="true">
                <i [style.--share]="stat.share"></i>
              </div>
            </div>
          }
        </div>
      </header>

      <div class="dm-layout two">
        <section class="dm-card list" aria-label="User list">
          @if (store.loading()) {
            <mat-progress-bar mode="indeterminate" aria-label="Loading users" />
          }
          @if (store.error(); as message) {
            <p class="dm-notice" role="alert">{{ message }}</p>
          }
          @if (store.actionError(); as message) {
            <p class="dm-notice" role="alert">{{ message }}</p>
          }

          <app-user-table
            [users]="store.users()"
            [currentUserId]="session.user()?.id ?? null"
            [busyIds]="store.busyIds()"
            (roleChange)="askToChangeRole($event)"
          />
          <div class="dm-foot">
            <app-pager
              [page]="store.page()"
              [pageCount]="store.pageCount()"
              (pageChange)="store.load($event)"
            />
          </div>
        </section>

        <section
          class="dm-card dm-pad dm-fields create sticky"
          style="--dm-delay: 0.22s"
          aria-labelledby="new-user"
        >
          <h2 id="new-user">New user</h2>
          <p class="dm-sub">They can sign in with this email and password straight away.</p>
          <app-user-create-form
            [busy]="store.creating()"
            [error]="store.createError()"
            (created)="create($event)"
          />
        </section>
      </div>
    </section>
  `,
})
export class UsersPage {
  protected readonly store = inject(UsersStore);
  protected readonly session = inject(AuthSession);
  private readonly dialog = inject(MatDialog);
  private readonly form = viewChild(UserCreateFormComponent);

  /** How many of the accounts on screen hold each role, and each one's share of them (for the bar). */
  protected readonly stats = computed(() => {
    const users = this.store.users();
    return (['Admin', 'Manager', 'Viewer'] as const satisfies readonly Role[]).map((role) => {
      const count = users.filter((user) => user.role === role).length;
      return {
        role,
        count,
        share: users.length === 0 ? 0 : Math.round((count / users.length) * 100),
      };
    });
  });
  protected readonly statsLabel = computed(() =>
    this.store.pageCount() > 1 ? 'Accounts by role, on this page' : 'Accounts by role',
  );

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
