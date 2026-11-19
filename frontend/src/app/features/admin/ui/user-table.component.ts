import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import type { Role, UserProfile } from '../../../shared/api/models';
import { initials } from '../../../shared/ui/initials';

export interface RoleChange {
  readonly user: UserProfile;
  readonly role: Role;
}

const ROLES: readonly Role[] = ['Viewer', 'Manager', 'Admin'];

/** How strong a role is, for the pill's colour (`.dm-pick`): ink for an Admin, sunk for a Manager, plain for a Viewer. */
const LEVEL: Readonly<Record<Role, 'high' | 'mid' | 'low'>> = {
  Admin: 'high',
  Manager: 'mid',
  Viewer: 'low',
};

/**
 * The users, with a role chooser per row. Names and emails are shown as text. Choosing a role does not change anything here: the choice is
 * handed up, and the box goes back to what the server has until the server agrees (so a refused or cancelled change leaves no wrong value).
 * The look is the console's shared one (`styles/_console-pages.scss`).
 */
@Component({
  selector: 'app-user-table',
  changeDetection: ChangeDetectionStrategy.OnPush,
  styles: `
    .email {
      color: var(--dm-muted);
    }
  `,
  template: `
    <div class="dm-table-scroll">
      <table class="dm-table">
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
          @for (user of users(); track user.id; let i = $index) {
            <tr [class.busy]="busyIds().has(user.id)" [style.--i]="i < 12 ? i : 12">
              <td>
                <div class="dm-who">
                  <span
                    class="dm-avatar"
                    aria-hidden="true"
                    [attr.data-initials]="initialsOf(user.displayName)"
                  ></span>
                  <span>
                    {{ user.displayName }}
                    @if (user.id === currentUserId()) {
                      <span class="muted">(you)</span>
                    }
                  </span>
                </div>
              </td>
              <td class="email">{{ user.email }}</td>
              <td>
                <span class="dm-pick" [attr.data-level]="levelOf(user.role)">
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
                </span>
              </td>
              <td>{{ user.department }}</td>
              <td>
                <span class="dm-chip">{{ user.language }}</span>
              </td>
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
  protected readonly initialsOf = initials;
  protected readonly levelOf = (role: Role) => LEVEL[role];

  protected choose(event: Event, user: UserProfile): void {
    const select = event.target as HTMLSelectElement;
    const role = ROLES.find((r) => r === select.value);
    select.value = user.role; // back to what the server has, until it agrees
    if (role !== undefined && role !== user.role) {
      this.roleChange.emit({ user, role });
    }
  }
}
