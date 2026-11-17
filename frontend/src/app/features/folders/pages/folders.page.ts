import { ChangeDetectionStrategy, Component, inject, viewChild } from '@angular/core';
import { MatProgressBar } from '@angular/material/progress-bar';
import { HasRoleDirective } from '../../../shared/directives/has-role.directive';
import { EmptyStateComponent } from '../../../shared/ui/empty-state.component';
import { FoldersStore } from '../data-access/folders.store';
import { FolderCreateFormComponent, NewFolder } from '../ui/folder-create-form.component';
import { FolderListComponent } from '../ui/folder-list.component';

@Component({
  selector: 'app-folders-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [FoldersStore],
  imports: [
    MatProgressBar,
    HasRoleDirective,
    EmptyStateComponent,
    FolderListComponent,
    FolderCreateFormComponent,
  ],
  template: `
    <section class="page">
      <div class="page-header">
        <h1>Folders</h1>
      </div>

      @if (store.loading()) {
        <mat-progress-bar mode="indeterminate" aria-label="Loading folders" />
      }
      @if (store.error(); as message) {
        <p class="error-text" role="alert">{{ message }}</p>
      }

      @if (store.folders().length > 0) {
        <app-folder-list [folders]="store.folders()" />
      } @else if (!store.loading() && store.error() === null) {
        <app-empty-state
          title="No folders yet"
          hint="You will see a folder here once an administrator gives you access to it."
        />
      }

      <!-- Usability only: the API refuses everybody but an Admin (403). -->
      <section *appHasRole="'Admin'" aria-labelledby="new-folder">
        <h2 id="new-folder">New folder</h2>
        <app-folder-create-form
          [busy]="store.creating()"
          [error]="store.createError()"
          (created)="create($event)"
        />
      </section>
    </section>
  `,
})
export class FoldersPage {
  protected readonly store = inject(FoldersStore);
  private readonly form = viewChild(FolderCreateFormComponent);

  constructor() {
    this.store.load();
  }

  protected create(folder: NewFolder): void {
    this.store.create(folder.name, folder.description, () => this.form()?.reset());
  }
}
