import { ChangeDetectionStrategy, Component, input, output, signal } from '@angular/core';
import { MatButton } from '@angular/material/button';
import type { FolderAccessLevel, UserProfile } from '../../../shared/api/models';

export interface GrantView {
  readonly userId: string;
  readonly email: string;
  readonly displayName: string;
  readonly access: FolderAccessLevel;
}

const LEVELS: readonly FolderAccessLevel[] = ['Read', 'Write'];

/**
 * Who may read or write one folder. Edits are handed up one by one; nothing is saved here. Read lets a person see and ask about the
 * documents; Write also lets a Manager upload and delete. Admins see every folder whatever is listed.
 */
@Component({
  selector: 'app-grants-editor',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatButton],
  styles: `
    table {
      width: 100%;
      border-collapse: collapse;
    }
    th,
    td {
      padding: 0.5rem 0.75rem;
      text-align: left;
      border-bottom: 1px solid var(--mat-sys-outline-variant);
      overflow-wrap: anywhere;
    }
    select {
      font: inherit;
      padding: 0.25rem;
    }
    .add {
      display: flex;
      flex-wrap: wrap;
      gap: 0.5rem;
      align-items: center;
      margin-top: 1rem;
    }
  `,
  template: `
    @if (rows().length > 0) {
      <table>
        <caption class="visually-hidden">
          People with access to this folder
        </caption>
        <thead>
          <tr>
            <th scope="col">Person</th>
            <th scope="col">Access</th>
            <th scope="col"><span class="visually-hidden">Remove</span></th>
          </tr>
        </thead>
        <tbody>
          @for (row of rows(); track row.userId) {
            <tr>
              <td>
                {{ row.displayName }} <span class="muted">{{ row.email }}</span>
              </td>
              <td>
                <select
                  [attr.aria-label]="'Access of ' + row.displayName"
                  [value]="row.access"
                  (change)="chooseAccess($event, row)"
                >
                  @for (level of levels; track level) {
                    <option [value]="level" [selected]="level === row.access">{{ level }}</option>
                  }
                </select>
              </td>
              <td>
                <button
                  mat-button
                  type="button"
                  [attr.aria-label]="'Remove access of ' + row.displayName"
                  (click)="removed.emit(row.userId)"
                >
                  Remove
                </button>
              </td>
            </tr>
          }
        </tbody>
      </table>
    } @else {
      <p class="muted">Nobody has been given access to this folder (an Admin always can).</p>
    }

    @if (addable().length > 0) {
      <div class="add">
        <label for="grant-user">Add a person</label>
        <select id="grant-user" #user (change)="chosen.set(user.value)">
          <option value="">Choose…</option>
          @for (candidate of addable(); track candidate.id) {
            <option [value]="candidate.id">
              {{ candidate.displayName }} ({{ candidate.email }})
            </option>
          }
        </select>
        <label for="grant-level" class="visually-hidden">Access for the new person</label>
        <select id="grant-level" #level>
          @for (option of levels; track option) {
            <option [value]="option">{{ option }}</option>
          }
        </select>
        <button
          mat-stroked-button
          type="button"
          [disabled]="chosen() === ''"
          (click)="add(user, level)"
        >
          Add
        </button>
      </div>
    }
  `,
})
export class GrantsEditorComponent {
  readonly rows = input.required<readonly GrantView[]>();
  /** People who have no grant yet. */
  readonly addable = input<readonly UserProfile[]>([]);

  readonly added = output<{ userId: string; access: FolderAccessLevel }>();
  readonly accessChange = output<{ userId: string; access: FolderAccessLevel }>();
  readonly removed = output<string>();

  protected readonly levels = LEVELS;
  protected readonly chosen = signal('');

  protected chooseAccess(event: Event, row: GrantView): void {
    const access = LEVELS.find((l) => l === (event.target as HTMLSelectElement).value);
    if (access !== undefined && access !== row.access) {
      this.accessChange.emit({ userId: row.userId, access });
    }
  }

  protected add(user: HTMLSelectElement, level: HTMLSelectElement): void {
    const access = LEVELS.find((l) => l === level.value);
    if (user.value !== '' && access !== undefined) {
      this.added.emit({ userId: user.value, access });
      user.value = '';
      this.chosen.set('');
    }
  }
}
