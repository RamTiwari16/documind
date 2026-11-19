import { ChangeDetectionStrategy, Component, input, output, signal } from '@angular/core';
import { MatButton } from '@angular/material/button';
import type { FolderAccessLevel, UserProfile } from '../../../shared/api/models';
import { IconComponent } from '../../../shared/ui/icon.component';
import { initials } from '../../../shared/ui/initials';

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
 * The look is the console's shared one (`styles/_console-pages.scss`).
 */
@Component({
  selector: 'app-grants-editor',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatButton, IconComponent],
  styles: `
    :host {
      display: block;
    }
    .dm-table {
      --dm-table-min: 30rem;
    }
    .email {
      display: block;
      margin-top: 0.1rem;
      color: var(--dm-muted);
      font-size: 0.8125rem;
      font-weight: 400;
      overflow-wrap: anywhere;
    }
    .col-access {
      width: 9rem;
    }
    .col-remove {
      width: 1%;
      text-align: right;
    }
    td.remove {
      text-align: right;
      white-space: nowrap;
    }
    .nobody {
      margin: 0;
      padding: 2rem 1.25rem;
      text-align: center;
    }
    .add {
      display: flex;
      flex-wrap: wrap;
      align-items: flex-end;
      gap: 0.75rem;
      padding: 0.9rem 1rem 1rem;
      border-top: 1px solid var(--dm-edge);
      background: color-mix(in srgb, var(--dm-sunk) 38%, var(--dm-raised));
    }
    .add .person {
      flex: 1 1 16rem;
      min-width: 0;
    }
    .add .person select {
      width: 100%;
    }
    .add button {
      min-height: 2.5rem;
    }
  `,
  template: `
    @if (rows().length > 0) {
      <div class="dm-table-scroll">
        <table class="dm-table">
          <caption class="visually-hidden">
            People with access to this folder
          </caption>
          <thead>
            <tr>
              <th scope="col">Person</th>
              <th scope="col" class="col-access">Access</th>
              <th scope="col" class="col-remove"><span class="visually-hidden">Remove</span></th>
            </tr>
          </thead>
          <tbody>
            @for (row of rows(); track row.userId; let i = $index) {
              <tr [style.--i]="i < 12 ? i : 12">
                <td>
                  <div class="dm-who">
                    <span
                      class="dm-avatar"
                      aria-hidden="true"
                      [attr.data-initials]="initialsOf(row.displayName)"
                    ></span>
                    <span>
                      {{ row.displayName }} <span class="email">{{ row.email }}</span>
                    </span>
                  </div>
                </td>
                <td>
                  <span class="dm-pick" [attr.data-level]="row.access === 'Write' ? 'high' : 'low'">
                    <select
                      [attr.aria-label]="'Access of ' + row.displayName"
                      [value]="row.access"
                      (change)="chooseAccess($event, row)"
                    >
                      @for (level of levels; track level) {
                        <option [value]="level" [selected]="level === row.access">
                          {{ level }}
                        </option>
                      }
                    </select>
                  </span>
                </td>
                <td class="remove">
                  <button
                    mat-button
                    type="button"
                    [attr.aria-label]="'Remove access of ' + row.displayName"
                    (click)="removed.emit(row.userId)"
                  >
                    <app-icon name="delete" /> Remove
                  </button>
                </td>
              </tr>
            }
          </tbody>
        </table>
      </div>
    } @else {
      <p class="nobody dm-muted">
        Nobody has been given access to this folder (an Admin always can).
      </p>
    }

    @if (addable().length > 0) {
      <div class="add">
        <div class="person">
          <label for="grant-user" class="dm-caption dm-label">Add a person</label>
          <select id="grant-user" class="dm-select" #user (change)="chosen.set(user.value)">
            <option value="">Choose…</option>
            @for (candidate of addable(); track candidate.id) {
              <option [value]="candidate.id">
                {{ candidate.displayName }} ({{ candidate.email }})
              </option>
            }
          </select>
        </div>
        <label for="grant-level" class="visually-hidden">Access for the new person</label>
        <select id="grant-level" class="dm-select" #level>
          @for (option of levels; track option) {
            <option [value]="option">{{ option }}</option>
          }
        </select>
        <button
          mat-flat-button
          type="button"
          [disabled]="chosen() === ''"
          (click)="add(user, level)"
        >
          <app-icon name="add" /> Add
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
  protected readonly initialsOf = initials;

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
