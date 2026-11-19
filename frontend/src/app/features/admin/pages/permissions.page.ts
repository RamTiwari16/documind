import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MatButton } from '@angular/material/button';
import { MatDialog } from '@angular/material/dialog';
import { MatProgressBar } from '@angular/material/progress-bar';
import { confirm } from '../../../shared/ui/confirm-dialog.component';
import { PermissionsStore } from '../data-access/permissions.store';
import { GrantsEditorComponent } from '../ui/grants-editor.component';

/** Admin: who may read or write each folder. The whole set is saved at once, after the Admin has seen what changes. */
@Component({
  selector: 'app-permissions-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [PermissionsStore],
  imports: [MatButton, MatProgressBar, GrantsEditorComponent],
  styles: `
    .picker {
      display: flex;
      flex-wrap: wrap;
      align-items: flex-end;
      gap: 0.5rem 1rem;
      padding: 1rem 1.25rem 1.1rem;
    }
    .picker .field {
      flex: 1 1 18rem;
      max-width: 28rem;
    }
    .picker select {
      width: 100%;
    }
    .picker .hint {
      flex: 1 1 14rem;
      margin: 0;
      font-size: 0.8125rem;
      line-height: 1.5;
    }
    .stack {
      display: grid;
      /* minmax(0, ...): a plain column grows to the table's width and pushes the page sideways; this one lets the table scroll in its card. */
      grid-template-columns: minmax(0, 1fr);
      gap: 1rem;
    }
    /* The save bar sits under the table, in the card: the buttons first, then what state the draft is in. */
    .bar {
      padding-top: 0.9rem;
      border-top: 1px solid var(--dm-edge);
    }
    .state {
      margin-left: auto;
      font-size: 0.875rem;
    }
    .state.dirty {
      display: inline-flex;
      align-items: center;
      gap: 0.5rem;
      color: var(--dm-warn);
      font-weight: 600;
    }
    .state.dirty::before {
      content: '';
      width: 0.5rem;
      height: 0.5rem;
      border-radius: 50%;
      background: currentColor;
      animation: dm-pulse 1.2s ease-in-out infinite;
    }
    .state.saved {
      color: var(--dm-ok);
      font-weight: 600;
    }
  `,
  template: `
    <section class="page">
      <header class="dm-head">
        <div>
          <p class="dm-caption">Administration</p>
          <h1>Folder permissions</h1>
          <p class="dm-sub">
            Choose a folder, then decide who may read it and who may also upload. Nothing changes
            until you save.
          </p>
        </div>
        @if (store.folderId() !== null && !store.grantsLoading()) {
          <div class="dm-stats" role="group" aria-label="Access to this folder">
            @for (stat of stats(); track stat.label; let n = $index) {
              <div class="dm-stat" [style.--n]="n">
                <span class="dm-caption">{{ stat.label }}</span>
                <b>{{ stat.count }}</b>
                <div class="dm-bar" aria-hidden="true">
                  <i [style.--share]="stat.share"></i>
                </div>
              </div>
            }
          </div>
        }
      </header>

      <div class="stack">
        <section class="dm-card picker">
          @if (store.loading() || store.grantsLoading()) {
            <mat-progress-bar mode="indeterminate" aria-label="Loading" />
          }
          <div class="field">
            <label for="folder" class="dm-caption dm-label">Folder</label>
            <select
              id="folder"
              class="dm-select"
              #folder
              (change)="store.selectFolder(folder.value === '' ? null : folder.value)"
            >
              <option value="">Choose a folder…</option>
              @for (item of store.folders(); track item.id) {
                <option [value]="item.id" [selected]="item.id === store.folderId()">
                  {{ item.name }}
                </option>
              }
            </select>
          </div>
          <p class="hint dm-muted">
            Read lets a person see the documents and ask about them. Write also lets a Manager
            upload and delete. Admins always see every folder.
          </p>
        </section>

        @if (store.error(); as message) {
          <p class="dm-notice" role="alert">{{ message }}</p>
        }

        @if (store.folderId() !== null && !store.grantsLoading()) {
          <section class="dm-card" style="--dm-delay: 0.18s" aria-label="Who has access">
            <app-grants-editor
              [rows]="store.draft()"
              [addable]="store.addable()"
              (added)="store.add($event.userId, $event.access)"
              (accessChange)="store.setAccess($event.userId, $event.access)"
              (removed)="store.remove($event)"
            />

            @if (store.saveError(); as message) {
              <p class="dm-notice" role="alert">{{ message }}</p>
            }

            <div class="bar dm-foot">
              <button
                mat-flat-button
                type="button"
                [disabled]="!store.dirty() || store.saving()"
                (click)="save()"
              >
                Save permissions
              </button>
              <button
                mat-button
                type="button"
                [disabled]="!store.dirty() || store.saving()"
                (click)="store.discard()"
              >
                Discard changes
              </button>
              @if (store.dirty()) {
                <span class="state dirty" role="status">You have unsaved changes.</span>
              } @else if (store.justSaved()) {
                <span class="state saved" role="status"
                  >Saved. The new access applies from the next request.</span
                >
              }
            </div>
          </section>
        }
      </div>
    </section>
  `,
})
export class PermissionsPage {
  protected readonly store = inject(PermissionsStore);

  /** The people with access to the chosen folder (as drafted, so it follows an edit), and how many of them may read only and write. */
  protected readonly stats = computed(() => {
    const rows = this.store.draft();
    const share = (n: number) => (rows.length === 0 ? 0 : Math.round((n / rows.length) * 100));
    const writers = rows.filter((row) => row.access === 'Write').length;
    return [
      { label: 'With access', count: rows.length, share: rows.length === 0 ? 0 : 100 },
      { label: 'Read', count: rows.length - writers, share: share(rows.length - writers) },
      { label: 'Write', count: writers, share: share(writers) },
    ];
  });
  private readonly dialog = inject(MatDialog);

  constructor() {
    this.store.load();
  }

  /** Saving an emptied folder takes access away from everybody, so it is confirmed first. */
  protected save(): void {
    if (this.store.draft().length > 0) {
      this.store.save();
      return;
    }

    confirm(this.dialog, {
      title: 'Remove everybody’s access?',
      message: 'Nobody except an Admin will be able to read or write this folder.',
      confirmLabel: 'Remove access',
    }).subscribe((confirmed) => {
      if (confirmed) {
        this.store.save();
      }
    });
  }
}
