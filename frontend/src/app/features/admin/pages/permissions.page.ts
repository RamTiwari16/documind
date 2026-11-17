import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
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
    select {
      font: inherit;
      padding: 0.5rem;
      max-width: 100%;
    }
    .bar {
      display: flex;
      flex-wrap: wrap;
      gap: 0.5rem;
      align-items: center;
      margin-top: 1rem;
    }
  `,
  template: `
    <section class="page">
      <div class="page-header">
        <h1>Folder permissions</h1>
      </div>

      @if (store.loading() || store.grantsLoading()) {
        <mat-progress-bar mode="indeterminate" aria-label="Loading" />
      }
      @if (store.error(); as message) {
        <p class="error-text" role="alert">{{ message }}</p>
      }

      <label for="folder">Folder</label>
      <select
        id="folder"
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

      @if (store.folderId() !== null && !store.grantsLoading()) {
        <app-grants-editor
          [rows]="store.draft()"
          [addable]="store.addable()"
          (added)="store.add($event.userId, $event.access)"
          (accessChange)="store.setAccess($event.userId, $event.access)"
          (removed)="store.remove($event)"
        />

        @if (store.saveError(); as message) {
          <p class="error-text" role="alert">{{ message }}</p>
        }

        <div class="bar">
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
            <span class="muted" role="status">You have unsaved changes.</span>
          } @else if (store.justSaved()) {
            <span role="status">Saved. The new access applies from the next request.</span>
          }
        </div>
      }
    </section>
  `,
})
export class PermissionsPage {
  protected readonly store = inject(PermissionsStore);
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
