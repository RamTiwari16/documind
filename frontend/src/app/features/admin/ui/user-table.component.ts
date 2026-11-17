import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import type { Role, UserProfile } from '../../../shared/api/models';

export interface RoleChange {
  readonly user: UserProfile;
  readonly role: Role;
}

const ROLES: readonly Role[] = ['Viewer', 'Manager', 'Admin'];

/**
 * The users, with a role chooser per row. Names and emails are shown as text. Choosing a role does not change anything here: the choice is
 * handed up, and the box goes back to what the server has until the server agrees (so a refused or cancelled change leaves no wrong value).
 */
@Component({
  selector: 'app-user-table',
  changeDetection: ChangeDetectionStrategy.OnPush,
  styles: `
    .scroll {
      overflow-x: auto;
    }
    table {
      width: 100%;
      border-collapse: collapse;
    }
    th,
    td {
      padding: 0.5rem 0.75rem;
      text-align: left;
      border-bottom: 1px solid var(--mat-sys-outline-variant);
    }
    td {
      overflow-wrap: anywhere;
    }
    select {
      font: inherit;
      padding: 0.25rem;
    }
  `,
  template: `
    <div class="scroll">
      <table>
        <caption class="visually-hidden">
          Users
        </caption>
        <thead>
          <tr>
            <th scope="col">Name</th>
            <th scope="col">Email</th>
            <th scope="col">Role</th>
            <th scope="col">Department</th>
            <th scope="col">Language</th>
          </tr>
        </thead>
        <tbody>
          @for (user of users(); track user.id) {
            <tr>
              <td>
                {{ user.displayName }}
                @if (user.id === currentUserId()) {
                  <span class="muted">(you)</span>
                }
              </td>
              <td>{{ user.email }}</td>
              <td>
                <select
                  [attr.aria-label]="'Role of ' + user.displayName"
                  [value]="user.role"
                  [disabled]="busyIds().has(user.id)"
                  (change)="choose($event, user)"
                >
                  @for (role of roles; track role) {
                    <option [value]="role" [selected]="role === user.role">{{ role }}</option>
                  }
                </select>
              </td>
              <td>{{ user.department }}</td>
              <td>{{ user.language }}</td>
            </tr>
          }
        </tbody>
      </table>
    </div>
  `,
})
export class UserTableComponent {
  readonly users = input.required<readonly UserProfile[]>();
  readonly currentUserId = input<string | null>(null);
  readonly busyIds = input<ReadonlySet<string>>(new Set());

  readonly roleChange = output<RoleChange>();

  protected readonly roles = ROLES;

  protected choose(event: Event, user: UserProfile): void {
    const select = event.target as HTMLSelectElement;
    const role = ROLES.find((r) => r === select.value);
    select.value = user.role; // back to what the server has, until it agrees
    if (role !== undefined && role !== user.role) {
      this.roleChange.emit({ user, role });
    }
  }
}
